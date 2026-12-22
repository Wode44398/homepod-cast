"""GitHub 分享封面 1280×640：python tools/social/cover.py  → docs/social-preview.png。实物取界面用的同一套渲染图。"""
import os
import numpy as np
from PIL import Image, ImageDraw, ImageFont
R = os.path.normpath(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..'))
A = os.path.join(R, 'src/HomePodCast.Web/src/assets/devices/homepod-midnight-')
W, H, S = 1280, 640, 2                       # 两倍画，最后缩
w, h = W * S, H * S
y, x = np.mgrid[0:h, 0:w].astype(np.float32) / S
CX, DESK, FOOT = 905, 512, 556               # 音箱中线、墙与搁板交线、落地点
t = np.clip(y / DESK, 0, 1)[..., None]
wall = np.array([13, 14, 17]) * (1 - t) + np.array([23, 24, 29]) * t
u = np.clip((y - DESK) / (H - DESK), 0, 1)[..., None]
img = np.where(y[..., None] < DESK, wall, np.array([19, 20, 24]) * (1 - u) + np.array([30, 31, 37]) * u) / 255
q = np.where(y < DESK, y, DESK - (y - DESK) * 1.1)
refl = np.where(y < DESK, 1, .55 * np.exp(-(y - DESK) / 60))
for cx, col in ((CX - 175, (1, .36, .13)), (CX + 175, (.17, .34, 1))):
    d = np.hypot(x - cx, q - 300)
    img += (1 - img) * (1 - np.exp(-(.95 * refl / (1 + (d / 125) ** 2) ** 1.3)[..., None] * np.array(col)))

k = 620 * S / 760                            # 素材 760 宽 → 画面里 620
base = Image.open(A + 'base.webp').convert('RGBA'); rim = Image.open(A + 'rim.webp').convert('RGBA').split()[3]
size = (round(base.width * k), round(base.height * k))
px, py = round(CX * S - size[0] / 2), round(FOOT * S - size[1] * .85354)
def full(im):
    c = Image.new(im.mode, (w, h), 0); c.paste(im.resize(size, Image.LANCZOS), (px, py)); return np.asarray(c, float) / 255
b = full(base); img = img * (1 - b[..., 3:]) + b[..., :3] * b[..., 3:]
rl = full(rim)[..., None]; rr = full(rim.transpose(Image.FLIP_LEFT_RIGHT))[..., None]
img = img + rl * np.array([1, .62, .42]) * .95 + rr * np.array([.49, .63, 1]) * .95
# 顶灯：触控面椭圆里左暖右冷、中间发白
ex, ey = (px + .5 * size[0]) / S, (py + .23558 * size[1]) / S
rx, ry = .15718 * size[0] / S, .03088 * size[1] / S
e = np.clip((1 - np.hypot((x - ex) / rx, (y - ey) / ry)) * 9, 0, 1)[..., None]
m = np.clip((x - ex) / rx, -1, 1)[..., None]
lamp = np.where(m < 0, np.array([1, .95, .93]) * (1 + m) - m * np.array([1, .50, .28]), np.array([1, .95, .93]) * (1 - m) + m * np.array([.36, .52, 1]))
img = img * (1 - e * .92) + lamp * e * .92
img += (np.random.default_rng(1).random((h, w, 1)) - .5) * 2.4 / 255
im = Image.fromarray((np.clip(img, 0, 1) * 255 + .5).astype('uint8'))
d = ImageDraw.Draw(im)
def font(px, name):
    f = ImageFont.truetype(r'C:\Windows\Fonts\SegUIVar.ttf', px * S); f.set_variation_by_axes(name); return f
d.text((84 * S, 214 * S), 'HomePod Cast', font=font(74, [600, 36]), fill='#f1f0ed')
d.text((88 * S, 326 * S), 'Your PC’s sound,\nlive on your HomePod.', font=font(33, [400, 36]), fill='#a9aab1', spacing=10 * S)
im.resize((W, H), Image.LANCZOS).save(os.path.join(R, 'docs/social-preview.png'), optimize=True)
