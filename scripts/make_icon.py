"""生成 EchoScribe 应用图标（纯标准库，输出 256x256 PNG-in-ICO）。"""
import os
import struct
import zlib

W = H = 256
OUT = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))),
                   "assets", "icon.ico")

pixels = bytearray(W * H * 4)


def blend(x, y, r, g, b, a):
    if a <= 0 or not (0 <= x < W and 0 <= y < H):
        return
    i = (y * W + x) * 4
    if a >= 1:
        pixels[i:i + 4] = bytes((r, g, b, 255))
        return
    old_a = pixels[i + 3] / 255.0
    new_a = a + old_a * (1 - a)
    if new_a <= 0:
        return
    for k, c in enumerate((r, g, b)):
        old = pixels[i + k] / 255.0
        pixels[i + k] = int(max(0, min(255, ((c / 255.0) * a + old * old_a * (1 - a)) / new_a * 255)))
    pixels[i + 3] = int(new_a * 255)


def in_rounded(x, y, left, top, right, bottom, radius):
    if not (left <= x <= right and top <= y <= bottom):
        return False
    cx = min(max(x, left + radius), right - radius)
    cy = min(max(y, top + radius), bottom - radius)
    return (x - cx) ** 2 + (y - cy) ** 2 <= radius ** 2


def smoothstep(edge0, edge1, x):
    t = max(0.0, min(1.0, (x - edge0) / (edge1 - edge0)))
    return t * t * (3 - 2 * t)


# 背景：蓝紫对角渐变圆角方块
for y in range(H):
    for x in range(W):
        if not in_rounded(x + 0.5, y + 0.5, 8, 8, 247, 247, 56):
            continue
        # 边缘 1px 抗锯齿
        cov = 1.0
        for dx, dy in ((0.25, 0.25), (0.75, 0.25), (0.25, 0.75), (0.75, 0.75)):
            pass
        t = smoothstep(0.0, 1.0, (x / W * 0.55 + y / H * 0.45))
        r = int(78 + (150 - 78) * t)
        g = int(126 + (96 - 126) * t)
        b = int(255 + (250 - 255) * t)
        blend(x, y, r, g, b, 1.0)

# 顶部柔光
for y in range(H):
    for x in range(W):
        if pixels[(y * W + x) * 4 + 3] == 0:
            continue
        glow = max(0.0, 1.0 - (abs(x - 70) + abs(y - 40)) / 190.0) * 0.16
        if glow > 0:
            blend(x, y, 255, 255, 255, glow)

# 中央声波：5 根圆角音量柱
bars = [(86, 96, 22, 64), (116, 68, 22, 120), (146, 48, 22, 160),
        (176, 78, 22, 100), (206, 104, 22, 48)]
for bx, by, bw, bh in bars:
    for y in range(by, by + bh):
        for x in range(bx, bx + bw):
            if in_rounded(x + 0.5, y + 0.5, bx, by, bx + bw - 1, by + bh - 1, 10):
                blend(x, y, 255, 255, 255, 0.97)

# 右下角状态点（绿色）
for y in range(186, 222):
    for x in range(186, 222):
        if (x - 204) ** 2 + (y - 204) ** 2 <= 17 ** 2:
            blend(x, y, 61, 220, 151, 1.0)
for y in range(192, 216):
    for x in range(192, 216):
        if (x - 204) ** 2 + (y - 204) ** 2 <= 10 ** 2:
            blend(x, y, 255, 255, 255, 0.30)

# 组装 PNG（256x256，用于高分屏）
raw = bytearray()
for y in range(H):
    raw.append(0)
    raw.extend(pixels[y * W * 4:(y + 1) * W * 4])


def png_chunk(tag, data):
    return (struct.pack(">I", len(data)) + tag + data +
            struct.pack(">I", zlib.crc32(tag + data) & 0xFFFFFFFF))


png = (b"\x89PNG\r\n\x1a\n" +
       png_chunk(b"IHDR", struct.pack(">IIBBBBB", W, H, 8, 6, 0, 0, 0)) +
       png_chunk(b"IDAT", zlib.compress(bytes(raw), 9)) +
       png_chunk(b"IEND", b""))

# 组装 DIB（32x32 BMP 帧，兼容 Inno Setup / 资源编译器 / 老系统）
S = 32
small = []
scale = W // S
for sy in range(S):
    for sx in range(S):
        acc = [0, 0, 0, 0]
        for dy in range(scale):
            for dx in range(scale):
                i = ((sy * scale + dy) * W + (sx * scale + dx)) * 4
                for k in range(4):
                    acc[k] += pixels[i + k]
        small.append(tuple(v // (scale * scale) for v in acc))

dib = bytearray(struct.pack("<IiiHHIIiiII", 40, S, S * 2, 1, 32, 0,
                            S * S * 4 + (S // 8) * S, 0, 0, 0, 0))
for y in range(S - 1, -1, -1):
    for x in range(S):
        r, g, b, a = small[y * S + x]
        dib += bytes((b, g, r, a))
dib += bytes((S // 8) * S)  # AND mask：全 0（完全不透明）

# ICO：两帧
header = struct.pack("<HHH", 0, 1, 2)
entry_dib = struct.pack("<BBBBHHII", S, S, 0, 0, 1, 32, len(dib), 6 + 16 * 2)
entry_png = struct.pack("<BBBBHHII", 0, 0, 0, 0, 1, 32, len(png), 6 + 16 * 2 + len(dib))
ico = header + entry_dib + entry_png + bytes(dib) + png

os.makedirs(os.path.dirname(OUT), exist_ok=True)
with open(OUT, "wb") as f:
    f.write(ico)
print(f"wrote {OUT} ({len(ico)} bytes, DIB32 + PNG256)")
