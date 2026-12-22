"""生成 HomePod Cast 的全部图标（可复现：几何全写在这里，改完重跑即可）。

    python tools/icons/gen_icons.py                 # 写进 src/HomePodCast.App/Assets，并重出 EmbeddedAssetData.g.cs
    python tools/icons/gen_icons.py --out <目录>     # 先出到别处看效果，不动 Assets
    python tools/icons/gen_icons.py --preview <png> # 另出一张总览（新旧对比、各尺寸、各底色、托盘六枚）

依赖：cairosvg（SVG → PNG）、Pillow、numpy。本机 Python 里都有。

设计（和界面同一个房间：一台 HomePod 立在搁板上，声音是照在墙上的光，左声道暖、右声道冷）
  · 40 px 以上：夜里的墙 + 搁板，中间是渲染出来的实物（tools/icons/pod.png，
    由 tools/render/render_devices.py --icon 产出，两侧受光和顶灯都在图里），墙上两团光在这里画。
  · 16–32 px：实物缩到这么小只剩一团灰，改用手摆的几何——象牙色音箱 + 左右两段弧，左暖右冷。
  · 16–32 px 在像素格上单独摆：音箱边、弧的外沿都落在整像素上。

产物（Assets/）
  app.ico                           应用图标：16 20 24 32（手摆）40 48 64 128 256（母版）
  app-256.png                       窗口 / 任务栏 / 文档用
  tray-{idle,connected,streaming}-{light,dark}.ico   托盘，各含 16 20 24 32 40 48 64
      三种状态靠图形区分，不靠颜色：
        idle       空心音箱（外沿比实心的大一个线宽，补偿空心显小）
        connected  实心音箱 + 一对淡弧
        streaming  实心音箱 + 两对实弧
      音箱在三种状态里位置不变（推流时托盘在 streaming / connected 两帧间交替，只有弧在动）。
      light / dark 指任务栏底色：light = 浅色任务栏用深色图形。
  EmbeddedAssetData.g.cs            上面六枚托盘 ico 和 app-256.png 的 base64（程序从这里读，不走资源）
"""
from __future__ import annotations

import argparse
import base64
import io
import math
import os
import struct
import subprocess

import cairosvg
import numpy as np
from PIL import Image, ImageDraw, ImageFilter, ImageFont

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.normpath(os.path.join(HERE, "..", ".."))
ASSETS = os.path.join(ROOT, "src", "HomePodCast.App", "Assets")
SVG_DIR = os.path.join(HERE, "svg")

POD = os.path.join(HERE, "pod.png")
IVORY = "#F3EEE4"
WARM, COOL = "#FF9E6B", "#7EA0FF"   # 左 / 右声道，同界面的 --lch / --rch
BG = ("#24262D", "#0D0E11")      # 瓦片底：夜里的墙，上亮下暗
LID = "#1B1916"                  # 触控面：落在象牙上的墨

APP_SMALL = (16, 20, 24, 32)
APP_MASTER = (40, 48, 64, 128, 256)
TRAY_SIZES = (16, 20, 24, 32, 40, 48, 64)
TRAY_GLYPH = {"light": "#1A1A1A", "dark": "#FFFFFF"}

IDLE_GROW = 1.0                  # 托盘空心音箱比实心的外扩一个线宽：空心在视觉上显小，补回来
ARC_HALF = 36.0                  # 小尺寸 / 托盘：每段弧在水平线上下各张开多少度


# ---------------------------------------------------------------- 几何

def f(n: float) -> str:
    s = f"{n:.3f}".rstrip("0").rstrip(".")
    return s if s not in ("", "-0") else "0"


def barrel(cx: float, cy: float, a: float, b: float, n: float, steps: int = 180) -> str:
    """超椭圆 |x/a|^n + |y/b|^n = 1：HomePod 的侧影（略鼓的圆柱）。n 越大越方。"""
    pts = []
    for i in range(steps):
        t = 2 * math.pi * i / steps
        c, s = math.cos(t), math.sin(t)
        pts.append((cx + a * math.copysign(abs(c) ** (2 / n), c),
                    cy + b * math.copysign(abs(s) ** (2 / n), s)))
    return "M" + "L".join(f"{f(x)} {f(y)}" for x, y in pts) + "Z"


def ellipse(cx: float, cy: float, rx: float, ry: float) -> str:
    return (f"M{f(cx - rx)} {f(cy)}A{f(rx)} {f(ry)} 0 1 0 {f(cx + rx)} {f(cy)}"
            f"A{f(rx)} {f(ry)} 0 1 0 {f(cx - rx)} {f(cy)}Z")


def side_arcs(cx: float, cy: float, r: float, half_deg: float = ARC_HALF) -> str:
    """同一个圆在左右两侧的两段弧。"""
    a = math.radians(half_deg)
    dx, dy = r * math.cos(a), r * math.sin(a)
    return (f"M{f(cx + dx)} {f(cy - dy)}A{f(r)} {f(r)} 0 0 1 {f(cx + dx)} {f(cy + dy)}"
            f"M{f(cx - dx)} {f(cy - dy)}A{f(r)} {f(r)} 0 0 0 {f(cx - dx)} {f(cy + dy)}")


def lid(top: float, a: float, h: float, cx: float, snap: bool):
    """触控面椭圆：宽 0.6 个机身宽，离顶 15%。snap 时高度取整像素、落在像素行上。"""
    rx = 0.6 * a
    ry = 0.058 * h
    cy = top + 0.15 * h
    if snap:
        hp = max(1, round(2 * ry))
        y0 = round(cy - hp / 2)
        cy, ry = y0 + hp / 2, hp / 2
        rx = max(1.0, round(rx * 2) / 2)
    return cx, cy, rx, ry


# ---------------------------------------------------------------- 应用图标

def _tile_head(size: int, rx: float, extra_defs: str = "") -> str:
    return (f'<svg xmlns="http://www.w3.org/2000/svg" width="{size}" height="{size}" viewBox="0 0 {size} {size}">'
            f'<defs><linearGradient id="bg" x1="0" y1="0" x2="0" y2="1">'
            f'<stop offset="0" stop-color="{BG[0]}"/><stop offset="1" stop-color="{BG[1]}"/></linearGradient>'
            f'{extra_defs}</defs>'
            f'<rect width="{size}" height="{size}" rx="{f(rx)}" fill="url(#bg)"/>')


def app_master_png(size: int) -> bytes:
    """瓦片在 1024 上合成一次再缩：墙、两团光、搁板、实物、半像素亮边。"""
    n = 1024
    y, x = np.mgrid[0:n, 0:n].astype(float) / n
    desk = 0.765                                         # 墙和搁板的交线
    t = np.clip(y / desk, 0, 1)[..., None]
    wall = np.array([20, 21, 26]) * (1 - t) + np.array([33, 35, 42]) * t
    u = np.clip((y - desk) / (1 - desk), 0, 1)[..., None]
    img = np.where(y[..., None] < desk, wall, np.array([24, 25, 30]) * (1 - u) + np.array([40, 42, 50]) * u) / 255
    q = np.where(y < desk, y, desk - (y - desk) * 1.1)   # 搁板映出墙上的光
    refl = np.where(y < desk, 1, .6 * np.exp(-(y - desk) / .12))
    for cx, col in ((.27, (1, .36, .13)), (.73, (.17, .34, 1))):
        d = np.hypot(x - cx, q - .47)
        img += (1 - img) * (1 - np.exp(-(1.15 * refl / (1 + (d / .20) ** 2) ** 1.35)[..., None] * np.array(col)))
    tile = Image.fromarray((np.clip(img, 0, 1) * 255 + .5).astype("uint8")).convert("RGBA")
    pod = np.asarray(Image.open(POD).convert("RGBA"), float)
    h, w = pod.shape[:2]                                 # 影子在画框边上渐隐，不留切痕（范围收在机身之外）
    edge = np.minimum(np.minimum(np.arange(w), np.arange(w)[::-1])[None, :] / (w * .13), np.arange(h)[::-1][:, None] / (h * .06))
    pod = np.dstack([pod[..., :3], pod[..., 3] * np.clip(edge, 0, 1) ** 1.5])
    pod = Image.fromarray((pod + .5).astype("uint8"), "RGBA")
    k = int(n * .86)
    pod = pod.resize((k, k), Image.LANCZOS)
    tile.alpha_composite(pod, ((n - k) // 2, int(n * .865 - k * .925)))
    # 圆角与亮边：4 倍超采样的蒙版
    e = max(1, round(n / size * .5))
    big = Image.new("L", (n * 2, n * 2), 0)
    ImageDraw.Draw(big).rounded_rectangle((0, 0, n * 2 - 1, n * 2 - 1), radius=n * 2 * .2237, fill=255)
    mask = big.resize((n, n), Image.LANCZOS)
    inner = Image.new("L", (n * 2, n * 2), 0)
    ImageDraw.Draw(inner).rounded_rectangle((e * 2, e * 2, n * 2 - 1 - e * 2, n * 2 - 1 - e * 2), radius=n * 2 * .2237 - e * 2, fill=255)
    rim = Image.fromarray((np.clip(np.asarray(mask, float) - np.asarray(inner.resize((n, n), Image.LANCZOS), float), 0, 255) * .16).astype("uint8"))
    tile.alpha_composite(Image.merge("RGBA", (*[Image.new("L", (n, n), 255)] * 3, rim)))
    tile.putalpha(mask)
    im = tile.resize((size, size), Image.LANCZOS)
    if size <= 64:
        im = im.filter(ImageFilter.UnsharpMask(radius=.6, percent=70, threshold=0))
    out = io.BytesIO()
    im.save(out, format="PNG", optimize=True)
    return out.getvalue()


# 小尺寸手摆（像素）：瓦片圆角 rx、机身宽高、弧 [(半径, 线宽, 不透明度)]、要不要触控面。
# 弧的外沿都落在整像素上：16 → x=2，20 → x=2，24 → x=3，32 → x=4 / 7。
SMALL = {
    16: dict(rx=3.5, body=(6, 8), arcs=((5.5, 1.0, 1.0),), lid=False),
    20: dict(rx=4.5, body=(8, 10), arcs=((7.375, 1.25, 1.0),), lid=False),
    24: dict(rx=5.4, body=(10, 12), arcs=((8.25, 1.5, 1.0),), lid=True),
    32: dict(rx=7.2, body=(10, 12), arcs=((8.25, 1.5, 1.0), (11.25, 1.5, 0.6)), lid=True),
}


def app_small_svg(size: int) -> str:
    p = SMALL[size]
    cx = cy = size / 2
    a, b = p["body"][0] / 2, p["body"][1] / 2
    s = _tile_head(size, p["rx"])
    for r, w, op in p["arcs"]:
        right, left = side_arcs(cx, cy, r)[1:].split("M")
        for d, color in ((left, WARM), (right, COOL)):
            s += (f'<path d="M{d}" fill="none" stroke="{color}" stroke-width="{f(w)}"'
                  f' stroke-linecap="round" stroke-opacity="{f(op)}"/>')
    s += f'<path d="{barrel(cx, cy, a, b, 3.4)}" fill="{IVORY}"/>'
    if p["lid"]:
        s += f'<path d="{ellipse(*lid(cy - b, a, 2 * b, cx, snap=True))}" fill="{LID}"/>'
    return s + "</svg>"


def app_png(size: int) -> bytes:
    return png_bytes(app_small_svg(size), size) if size in SMALL else app_master_png(size)


# ---------------------------------------------------------------- 托盘图标

# 机身宽高（像素）。弧随尺寸线性走：线宽 s/16，外弧外沿贴 x=0，内弧在它里面隔一个线宽。
TRAY_BODY = {16: (6, 8), 20: (8, 10), 24: (10, 12), 32: (12, 16), 40: (16, 20), 48: (18, 24), 64: (24, 32)}


def tray_svg(size: int, state: str, color: str) -> str:
    cx = cy = size / 2
    w = size / 16
    r2 = size / 2 - w / 2
    r1 = r2 - 2 * w
    a, b = TRAY_BODY[size][0] / 2, TRAY_BODY[size][1] / 2
    s = f'<svg xmlns="http://www.w3.org/2000/svg" width="{size}" height="{size}" viewBox="0 0 {size} {size}">'

    def arc(r: float, op: float) -> str:
        return (f'<path d="{side_arcs(cx, cy, r)}" fill="none" stroke="{color}" stroke-width="{f(w)}"'
                f' stroke-linecap="round" stroke-opacity="{f(op)}"/>')

    if state == "idle":
        t = max(1.0, w)
        ga, gb = a + IDLE_GROW * t, b + IDLE_GROW * t
        d = barrel(cx, cy, ga, gb, 3.4) + barrel(cx, cy, ga - t, gb - t, 3.4)
        s += f'<path d="{d}" fill="{color}" fill-rule="evenodd"/>'
    else:
        if state == "connected":
            s += arc(r1, 0.5)
        else:
            s += arc(r1, 1.0) + arc(r2, 0.8)
        d = barrel(cx, cy, a, b, 3.4)
        if size >= 24:
            d += ellipse(*lid(cy - b, a, 2 * b, cx, snap=True))
        s += f'<path d="{d}" fill="{color}" fill-rule="evenodd"/>'
    return s + "</svg>"


# ---------------------------------------------------------------- 落盘

def png_bytes(svg: str, size: int) -> bytes:
    raw = cairosvg.svg2png(bytestring=svg.encode("utf-8"), output_width=size, output_height=size)
    out = io.BytesIO()
    Image.open(io.BytesIO(raw)).convert("RGBA").save(out, format="PNG", optimize=True)
    return out.getvalue()


def ico_bytes(frames: list[tuple[int, bytes]]) -> bytes:
    """ICONDIR + ICONDIRENTRY[] + 各帧 PNG（和旧图标同一种存法，IconLoader 认）。"""
    n = len(frames)
    head = struct.pack("<HHH", 0, 1, n)
    off = 6 + 16 * n
    entries = b""
    for size, buf in frames:
        wh = 0 if size >= 256 else size
        entries += struct.pack("<BBBBHHII", wh, wh, 0, 0, 1, 32, len(buf), off)
        off += len(buf)
    return head + entries + b"".join(buf for _, buf in frames)


def write_atomic(path: str, data: bytes) -> None:
    os.makedirs(os.path.dirname(path), exist_ok=True)
    tmp = path + ".tmp"
    with open(tmp, "wb") as fh:
        fh.write(data)
    os.replace(tmp, path)


EMBEDDED = (
    ("tray-idle-light.ico", "TrayIdleLight"),
    ("tray-idle-dark.ico", "TrayIdleDark"),
    ("tray-connected-light.ico", "TrayConnectedLight"),
    ("tray-connected-dark.ico", "TrayConnectedDark"),
    ("tray-streaming-light.ico", "TrayStreamingLight"),
    ("tray-streaming-dark.ico", "TrayStreamingDark"),
    ("app-256.png", "AppPng256"),
)


def write_embedded(assets: str) -> None:
    """重出 EmbeddedAssetData.g.cs：类声明之前的头注释原样保留，只换各常量的 base64。
    格式：每行 116 个 base64 字符，8 空格缩进，CRLF，UTF-8 无 BOM，文件以 } 结尾不带换行。"""
    path = os.path.join(assets, "EmbeddedAssetData.g.cs")
    with open(path, encoding="utf-8", newline="") as fh:
        text = fh.read()
    marker = "internal static class EmbeddedAssetData"
    head = text[: text.index(marker)]
    # 头注释里原先指向一个仓库里并不存在的 tools/gen-embedded-assets，改成指向本脚本。
    head = head.replace("由 tools/gen-embedded-assets（见 EmbeddedAssets.cs 注释）从 src/HomePodCast.App/Assets/*.ico 生成。",
                        "由 tools/icons/gen_icons.py 从 src/HomePodCast.App/Assets/ 下的 *.ico 与 app-256.png 生成。")
    blocks = []
    for fn, name in EMBEDDED:
        with open(os.path.join(assets, fn), "rb") as fh:
            b64 = base64.b64encode(fh.read()).decode("ascii")
        chunks = [b64[i:i + 116] for i in range(0, len(b64), 116)]
        lines = [f"    /// <summary>{fn}</summary>", f"    public const string {name} ="]
        lines += [f'        "{c}"' + (" +" if i < len(chunks) - 1 else ";") for i, c in enumerate(chunks)]
        blocks.append("\r\n".join(lines))
    out = head + marker + "\r\n{\r\n" + "\r\n\r\n".join(blocks) + "\r\n\r\n}"
    write_atomic(path, out.encode("utf-8"))


def generate(out: str, embed: bool, write_svg: bool) -> None:
    os.makedirs(out, exist_ok=True)
    app = [(s, app_png(s)) for s in sorted(APP_SMALL + APP_MASTER)]
    write_atomic(os.path.join(out, "app.ico"), ico_bytes(app))
    write_atomic(os.path.join(out, "app-256.png"), dict(app)[256])
    for state in ("idle", "connected", "streaming"):
        for theme, color in TRAY_GLYPH.items():
            frames = [(s, png_bytes(tray_svg(s, state, color), s)) for s in TRAY_SIZES]
            write_atomic(os.path.join(out, f"tray-{state}-{theme}.ico"), ico_bytes(frames))
    if write_svg:
        os.makedirs(SVG_DIR, exist_ok=True)
        for s in APP_SMALL:
            write_atomic(os.path.join(SVG_DIR, f"app-{s}.svg"), app_small_svg(s).encode("utf-8"))
        for state in ("idle", "connected", "streaming"):
            for s in (16, 32):
                write_atomic(os.path.join(SVG_DIR, f"tray-{state}-{s}.svg"),
                             tray_svg(s, state, TRAY_GLYPH["dark"]).encode("utf-8"))
    if embed:
        write_embedded(out)


# ---------------------------------------------------------------- 总览图（给人看的，不进产物）

def _ico_frame(path: str, size: int) -> Image.Image:
    with open(path, "rb") as fh:
        data = fh.read()
    n = struct.unpack_from("<H", data, 4)[0]
    for i in range(n):
        w, _, _, _, _, _, length, off = struct.unpack_from("<BBBBHHII", data, 6 + 16 * i)
        if (w or 256) == size:
            return Image.open(io.BytesIO(data[off:off + length])).convert("RGBA")
    raise KeyError(f"{path}: no {size}px frame")


def _font(px: int):
    for name in ("segoeui.ttf", "msyh.ttc", "arial.ttf"):
        try:
            return ImageFont.truetype(name, px)
        except OSError:
            continue
    return ImageFont.load_default()


def _sys_glyphs(px: int, color: str) -> list[Image.Image]:
    """系统托盘自带的几枚（Wi-Fi / 音量 / 电池），从 Segoe Fluent Icons 字体画出来当参照。"""
    for name in ("SegoeIcons.ttf", "segmdl2.ttf"):
        try:
            font = ImageFont.truetype(name, px)
        except OSError:
            continue
        out = []
        for ch in ("\uE701", "\uE767", "\uE83F"):
            im = Image.new("RGBA", (px, px), (0, 0, 0, 0))
            ImageDraw.Draw(im).text((px / 2, px / 2), ch, font=font, fill=color, anchor="mm")
            out.append(im)
        return out
    return []


def build_preview(new_dir: str, old_dir: str, path: str) -> None:
    W, H = 1560, 2300
    img = Image.new("RGBA", (W, H), "#F6F4EF")
    d = ImageDraw.Draw(img)
    f12, f14 = _font(12), _font(15)
    ink = "#1D1B18"
    app_new, app_old = os.path.join(new_dir, "app.ico"), os.path.join(old_dir, "app.ico")

    def panel(x, y, w, h, color):
        d.rounded_rectangle((x, y, x + w, y + h), radius=14, fill=color)

    def put(im, x, y, zoom=1):
        if zoom != 1:
            im = im.resize((im.width * zoom, im.height * zoom), Image.NEAREST)
        img.alpha_composite(im, (int(x), int(y)))
        return im.width

    # 一、新旧 256
    d.text((30, 22), "1  app 256 px: old / new", font=f14, fill=ink)
    for i, (bg, fg) in enumerate((("#EDEAE3", ink), ("#1C1B19", "#F1ECE2"))):
        x0 = 30 + i * 760
        panel(x0, 50, 740, 316, bg)
        put(_ico_frame(app_old, 256), x0 + 60, 80)
        put(_ico_frame(app_new, 256), x0 + 424, 80)
        d.text((x0 + 60, 342), "old", font=f12, fill=fg)
        d.text((x0 + 424, 342), "new", font=f12, fill=fg)

    # 二、新图标各尺寸 × 四种底
    y = 392
    d.text((30, y), "2  app sizes 64 48 40 32 24 20 16 (1:1), then 32 24 20 16 at 6x", font=f14, fill=ink)
    y += 30
    for label, bg, fg in (("light", "#F3F3F3", ink), ("dark", "#202020", "#EEE"),
                          ("taskbar dark", "#1C2128", "#EEE"), ("taskbar light", "#E4EAF2", ink)):
        panel(30, y, W - 60, 212, bg)
        d.text((44, y + 8), label, font=f12, fill=fg)
        x = 50
        for s in (64, 48, 40, 32, 24, 20, 16):
            put(_ico_frame(app_new, s), x, y + 40 + (64 - s))
            d.text((x, y + 110), str(s), font=f12, fill=fg)
            x += s + 22
        x += 20
        for s in (32, 24, 20, 16):
            put(_ico_frame(app_new, s), x, y + 10, zoom=6)
            x += s * 6 + 20
        x += 10
        put(_ico_frame(app_old, 32), x, y + 10, zoom=3)
        put(_ico_frame(app_old, 16), x + 110, y + 10, zoom=3)
        d.text((x, y + 112), "old 32 / 16 at 3x", font=f12, fill=fg)
        y += 222

    # 三、托盘
    d.text((30, y + 4), "3  tray: idle / connected / streaming", font=f14, fill=ink)
    y += 34
    states = ("idle", "connected", "streaming")
    for theme, bg, fg in (("dark", "#1C2128", "#EEE"), ("light", "#E4EAF2", ink)):
        new = {st: os.path.join(new_dir, f"tray-{st}-{theme}.ico") for st in states}
        old = {st: os.path.join(old_dir, f"tray-{st}-{theme}.ico") for st in states}
        # 3a 各尺寸 1:1
        panel(30, y, W - 60, 96, bg)
        d.text((44, y + 6), "16 20 24 32 40 48 64 at 1:1", font=f12, fill=fg)
        x = 46
        for st in states:
            for s in TRAY_SIZES:
                put(_ico_frame(new[st], s), x, y + 26 + (64 - s) // 2)
                x += s + 8
            x += 40
        y += 104
        # 3b 托盘实景：系统自带的三枚 + 我们的三枚，1:1 与 3x
        panel(30, y, W - 60, 84, bg)
        d.text((44, y + 6), "next to system glyphs (wifi / volume / battery): 1:1, 20 px, 3x", font=f12, fill=fg)
        row = _sys_glyphs(16, TRAY_GLYPH[theme]) + [_ico_frame(new[st], 16) for st in states]
        x = 60
        for im in row:
            put(im, x, y + 44)
            x += 28
        x += 40
        for im in _sys_glyphs(20, TRAY_GLYPH[theme]) + [_ico_frame(new[st], 20) for st in states]:
            put(im, x, y + 42)
            x += 34
        x += 40
        for im in row:
            put(im, x, y + 28, zoom=3)
            x += 66
        y += 92
        # 3c 放大看像素：新 16 ×8、新 20 ×6、新 24 ×5、旧 16 ×8
        panel(30, y, W - 60, 152, bg)
        d.text((44, y + 6), "new 16 at 8x / new 20 at 6x / new 24 at 5x / old 16 at 6x", font=f12, fill=fg)
        x = 46
        for st in states:
            put(_ico_frame(new[st], 16), x, y + 22, zoom=8)
            put(_ico_frame(new[st], 20), x + 134, y + 26, zoom=6)
            put(_ico_frame(new[st], 24), x + 260, y + 26, zoom=5)
            x += 392
        for st in states:
            put(_ico_frame(old[st], 16), x, y + 34, zoom=6)
            x += 104
        y += 162
    os.makedirs(os.path.dirname(path), exist_ok=True)
    img.crop((0, 0, W, min(H, y + 20))).convert("RGB").save(path, optimize=True)


def save_old(old_dir: str) -> None:
    """把仓库里（HEAD）的旧图标存一份，给总览图做对比。已有就不动。"""
    os.makedirs(old_dir, exist_ok=True)
    names = ["app.ico", "app-256.png"] + [f"tray-{s}-{t}.ico" for s in ("idle", "connected", "streaming") for t in TRAY_GLYPH]
    for name in names:
        dst = os.path.join(old_dir, name)
        if os.path.exists(dst):
            continue
        r = subprocess.run(["git", "-C", ROOT, "show", f"master:src/HomePodCast.App/Assets/{name}"], capture_output=True)
        if r.returncode == 0:
            write_atomic(dst, r.stdout)


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--out", default=ASSETS)
    ap.add_argument("--preview")
    ap.add_argument("--old", default=os.path.join(ROOT, ".artifacts", "icon", "old"))
    a = ap.parse_args()
    out = os.path.abspath(a.out)
    to_assets = os.path.normcase(out) == os.path.normcase(ASSETS)
    if a.preview:
        save_old(a.old)
    generate(out, embed=to_assets, write_svg=to_assets)
    if a.preview:
        build_preview(out, a.old, os.path.abspath(a.preview))
    print("wrote", out, "(Assets + EmbeddedAssetData.g.cs + svg)" if to_assets else "(staging)")


if __name__ == "__main__":
    main()
