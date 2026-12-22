"""把 render.ps1 的 PNG 压成界面直接用的 webp。

    python tools/render/pack.py .artifacts/render/out

base：RGBA 原样压；影子往画框边上渐隐，免得被切出一条直线；白色机身的影子整体收淡一些。
rim ：只留 alpha（= 受光亮度），颜色由界面染。几何信息合并成 geometry.json。
"""
import json, os, sys
import numpy as np
from PIL import Image

SRC = sys.argv[1]
DST = os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..', 'src', 'HomePodCast.Web', 'src', 'assets', 'devices')
os.makedirs(DST, exist_ok=True)
smooth = lambda t: np.clip(t, 0, 1) ** 2 * (3 - 2 * np.clip(t, 0, 1))
geo, total = {}, 0
for name in ('homepod', 'mini', 'box', 'speaker'):
    g = json.load(open(os.path.join(SRC, name + '.json')))
    geo['frame'] = [round(x * 100) for x in g.pop('frame')]     # 毫米
    for body in ('midnight', 'white'):
        a = np.asarray(Image.open(os.path.join(SRC, f'{name}-{body}-base.png')).convert('RGBA'), float) / 255
        h, w = a.shape[:2]
        x, y = np.arange(w) / w, np.arange(h) / h
        fx, fy = smooth(np.minimum(x, 1 - x) / .22), smooth((1 - y) / .07)
        r = np.asarray(Image.open(os.path.join(SRC, f'{name}-{body}-rim.png')).convert('RGBA'), float) / 255
        cov = r[..., 3]                                         # 机身覆盖率：剩下的都是影子
        a[..., 3] = np.maximum(cov, a[..., 3] * fx[None, :] * fy[:, None] * (1 if body == 'midnight' else .74))
        lum = (r[..., :3].max(-1) * r[..., 3]) ** (1.0 if body == 'midnight' else 1.15)
        lum[lum < .012] = 0
        rim = np.ones((h, w, 4)); rim[..., 3] = lum
        for kind, arr in (('base', a), ('rim', rim)):
            p = os.path.join(DST, f'{name}-{body}-{kind}.webp')
            Image.fromarray((np.clip(arr, 0, 1) * 255 + .5).astype('uint8'), 'RGBA').save(p, quality=84 if kind == 'base' else 70, alpha_quality=88 if kind == 'base' else 72, method=6)
            total += os.path.getsize(p)
        if body == 'midnight':     # 机身本体的外框（影子不算）：界面按它算多高多宽
            ys, xs = np.where(r[..., 3] > .5)
            g['box'] = [round(xs.min() / w, 4), round(ys.min() / h, 4), round((xs.max() + 1) / w, 4), round((ys.max() + 1) / h, 4)]
    geo[name] = g
json.dump(geo, open(os.path.join(DST, 'geometry.json'), 'w'), indent=1)
print(json.dumps(geo)); print(f'{total / 1024:.0f} KB')
