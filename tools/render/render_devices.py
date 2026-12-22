"""渲染界面舞台上的设备实物（Blender 无界面跑，Cycles）。

    blender -b --factory-startup -P tools/render/render_devices.py -- --out <目录> [--only homepod] [--samples 256] [--threads 12]

每台设备 × 两种机身（midnight 用在深色界面，white 用在浅色界面）各出两张：
    <设备>-<机身>-base.png   环境光下的本体 + 落在搁板上的接触阴影（阴影只在 alpha 里）
    <设备>-<机身>-rim.png    只有左后方一盏灯时的受光。设备左右对称，右边那盏直接把图镜像着用。
                             界面里拿它的亮度当蒙版、染成声道的颜色、按响度调浓淡，声音的光就真的打在机身上。
另出 <设备>.json：触控面椭圆、落地点在画面里的位置（0..1），界面靠它对齐顶灯。
加 --icon 只渲应用图标用的那台（白色机身立在暗处，左暖右冷、顶灯亮着），存成 icon-pod.png。
各设备互不依赖，可以用 --only / --body 拆成几份并行跑（见 render.ps1）。

所有设备同一台相机、同一个取景框、同一个比例，摆在一起就是真实的相对大小。
单位：1 = 100 mm。相机在 −y 方向略俯视，搁板是 z = 0。随后跑 pack.py 压成 webp。
"""
import bpy, json, math, os, sys
import numpy as np
from mathutils import Vector
from bpy_extras.object_utils import world_to_camera_view

argv = sys.argv[sys.argv.index('--') + 1:] if '--' in sys.argv else []
def opt(name, default):
    return argv[argv.index('--' + name) + 1] if '--' + name in argv else default

OUT = os.path.abspath(opt('out', 'out'))
ONLY = opt('only', '')
BODY = opt('body', '')
SAMPLES = int(opt('samples', '256'))
THREADS = int(opt('threads', '12'))
RES = int(opt('res', '760'))
os.makedirs(OUT, exist_ok=True)

FRAME_W, FRAME_H = 2.7, 2.5       # 取景框（单位同场景）
ELEV = math.radians(13.0)         # 俯角：看得见触控面，又还是「平视搁板」
DIST = 15.0


# ---------- 场景 ----------
def reset():
    bpy.ops.wm.read_factory_settings(use_empty=True)
    sc = bpy.context.scene
    sc.render.engine = 'CYCLES'
    sc.cycles.device = 'CPU'
    sc.cycles.samples = SAMPLES
    sc.cycles.use_adaptive_sampling = True
    sc.cycles.adaptive_threshold = .008
    sc.cycles.use_denoising = True
    sc.cycles.denoiser = 'OPENIMAGEDENOISE'
    sc.cycles.max_bounces = 6
    sc.render.threads_mode = 'FIXED'
    sc.render.threads = THREADS
    sc.render.film_transparent = True
    sc.render.resolution_x = RES
    sc.render.resolution_y = round(RES * FRAME_H / FRAME_W)
    sc.render.image_settings.file_format = 'PNG'
    sc.render.image_settings.color_mode = 'RGBA'
    sc.render.image_settings.color_depth = '16'
    sc.view_settings.view_transform = 'Standard'
    w = bpy.data.worlds.new('w'); sc.world = w
    w.use_nodes = True
    w.node_tree.nodes['Background'].inputs[1].default_value = 0
    return sc


def camera(sc):
    cam = bpy.data.cameras.new('cam'); ob = bpy.data.objects.new('cam', cam)
    sc.collection.objects.link(ob); sc.camera = ob
    aim = Vector((0, 0, .92))
    ob.location = aim + Vector((0, -math.cos(ELEV), math.sin(ELEV))) * DIST
    ob.rotation_euler = (aim - ob.location).to_track_quat('-Z', 'Y').to_euler()
    cam.sensor_fit = 'HORIZONTAL'
    cam.angle = 2 * math.atan(FRAME_W / 2 / DIST)
    return ob


def area(sc, loc, target, size, power, sy=None, color=(1, 1, 1)):
    l = bpy.data.lights.new('l', 'AREA'); l.shape = 'RECTANGLE'
    l.size = size; l.size_y = sy or size; l.energy = power; l.color = color
    ob = bpy.data.objects.new('l', l); sc.collection.objects.link(ob)
    ob.location = loc
    ob.rotation_euler = (Vector(target) - Vector(loc)).to_track_quat('-Z', 'Y').to_euler()
    ob.visible_camera = False
    return ob


def world(sc, v):
    sc.world.node_tree.nodes['Background'].inputs[0].default_value = (1, 1, 1, 1)
    sc.world.node_tree.nodes['Background'].inputs[1].default_value = v


# ---------- 材质 ----------
def mat(name, color, rough, spec=.5, coat=0., sheen=0., attr=None, metal=0.):
    m = bpy.data.materials.new(name); m.use_nodes = True
    nt = m.node_tree; b = nt.nodes['Principled BSDF']
    b.inputs['Base Color'].default_value = (*color, 1)
    b.inputs['Roughness'].default_value = rough
    b.inputs['Specular IOR Level'].default_value = spec
    b.inputs['Coat Weight'].default_value = coat
    b.inputs['Coat Roughness'].default_value = .06
    b.inputs['Sheen Weight'].default_value = sheen
    b.inputs['Sheen Roughness'].default_value = .45
    b.inputs['Metallic'].default_value = metal
    if attr:   # 织网：孔里露出的内层更深
        a = nt.nodes.new('ShaderNodeAttribute'); a.attribute_name = attr
        mix = nt.nodes.new('ShaderNodeMix'); mix.data_type = 'RGBA'
        mix.inputs['A'].default_value = (*[c * attr_dark[name] for c in color], 1)
        mix.inputs['B'].default_value = (*color, 1)
        nt.links.new(a.outputs['Fac'], mix.inputs['Factor'])
        nt.links.new(mix.outputs['Result'], b.inputs['Base Color'])
    return m
attr_dark = {}


# ---------- 几何 ----------
def net(x, y, row):
    """六角织网：x、y 以「一格宽」为单位，row 是行距。返回 0（孔心）..1（纱线脊）。"""
    j = np.floor(y / row)
    d1 = np.full(x.shape, 9.); d2 = np.full(x.shape, 9.)
    for dj in (-1, 0, 1, 2):
        jj = j + dj
        off = np.where(np.mod(jj, 2) == 1, .5, 0.)
        cx = np.round(x - off) + off
        for di in (-1, 0, 1):
            d = np.hypot(x - (cx + di), (y - jj * row) * .866 / row)
            nd1 = np.minimum(d1, d)
            d2 = np.where(d < d1, d1, np.minimum(d2, d))
            d1 = nd1
    e = (d2 - d1) / 2                      # 离格边的距离：0 在边上
    t = np.clip(e / .27, 0, 1)
    return np.sqrt(np.clip(1 - t * t, 0, 1))


def mesh_from_grid(name, X, Y, Z, attr=None, wrap=True):
    rows, cols = X.shape
    v = np.stack([X, Y, Z], -1).reshape(-1, 3)
    i = np.arange(rows - 1)[:, None]; j = np.arange(cols if wrap else cols - 1)[None, :]
    a = i * cols + j; b = i * cols + (j + 1) % cols
    q = np.stack([a, b, b + cols, a + cols], -1).reshape(-1, 4)
    me = bpy.data.meshes.new(name)
    me.vertices.add(len(v)); me.vertices.foreach_set('co', v.astype(np.float32).ravel())
    me.loops.add(q.size); me.loops.foreach_set('vertex_index', q.astype(np.int32).ravel())
    me.polygons.add(len(q)); me.polygons.foreach_set('loop_start', np.arange(0, q.size, 4, dtype=np.int32))
    me.update(calc_edges=True)
    me.polygons.foreach_set('use_smooth', np.ones(len(q), dtype=bool))
    if attr is not None:
        at = me.attributes.new('knit', 'FLOAT', 'POINT'); at.data.foreach_set('value', attr.astype(np.float32).ravel())
    me.validate()
    ob = bpy.data.objects.new(name, me); bpy.context.scene.collection.objects.link(ob)
    return ob


def revolve_knit(name, R, HH, n, r_top, r_bot, cells, depth, m, z0):
    """超椭圆旋转体 |r/R|^n + |z/HH|^n = 1，外面裹一层织网，从底边一直收到触控面边上。"""
    th = np.linspace(0, math.pi, 6000)             # 0 = 顶，π = 底
    r = R * np.abs(np.sin(th)) ** (2 / n); z = HH * np.sign(np.cos(th)) * np.abs(np.cos(th)) ** (2 / n)
    keep = ((z > 0) & (r >= r_top)) | ((z <= 0) & (r >= r_bot))
    r, z = r[keep][::-1], z[keep][::-1]
    s = np.concatenate([[0], np.cumsum(np.hypot(np.diff(r), np.diff(z)))])
    pitch = 2 * math.pi * R / cells                # 一格在最宽处多宽
    rows = int(s[-1] / pitch * 15)
    ss = np.linspace(0, s[-1], rows)
    r, z = np.interp(ss, s, r), np.interp(ss, s, z)
    tr, tz = np.gradient(r, ss), np.gradient(z, ss)
    ln = np.hypot(tr, tz); nr, nz = tz / ln, -tr / ln
    cols = cells * 14
    phi = np.linspace(0, 2 * math.pi, cols, endpoint=False)
    U, S = np.meshgrid(phi / (2 * math.pi) * cells, ss / pitch)
    h = net(U, S, .70)
    # 收边：靠近触控面和底边时织网压平，像缝进去一样
    edge = np.clip(np.minimum(ss, ss[-1] - ss) / (pitch * .9), 0, 1)[:, None]
    disp = depth * (h - 1) * edge
    rr = r[:, None] + nr[:, None] * disp; zz = z[:, None] + nz[:, None] * disp
    ob = mesh_from_grid(name, rr * np.sin(phi), -rr * np.cos(phi), zz + z0, attr=h * edge + (1 - edge) * .6)
    ob.data.materials.append(m)
    return ob, float(z[-1] + z0), float(r[-1])


def lathe(name, pts, m, seg=256):
    p = np.array(pts, float)
    phi = np.linspace(0, 2 * math.pi, seg, endpoint=False)
    ob = mesh_from_grid(name, p[:, :1] * np.sin(phi), -p[:, :1] * np.cos(phi), np.repeat(p[:, 1:], seg, 1))
    ob.data.materials.append(m)
    return ob


def fillet(r0, z0, r1, z1, k=10):
    """(r0,z0) → (r1,z1) 的四分之一圆角"""
    return [(r0 + (r1 - r0) * math.sin(a), z1 + (z0 - z1) * math.cos(a)) for a in np.linspace(0, math.pi / 2, k)]


def rounded_box(name, w, d, h, rad, bev, m, z0=0., seg=16):
    """俯视圆角矩形、上下棱倒小圆角的盒子"""
    def loop(inset):
        pts = []
        rr = max(1e-3, rad - inset); hx, hy = w / 2 - inset, d / 2 - inset
        for cx, cy, a0 in ((hx - rr, hy - rr, 0), (-hx + rr, hy - rr, 90), (-hx + rr, -hy + rr, 180), (hx - rr, -hy + rr, 270)):
            for a in np.linspace(a0, a0 + 90, seg):
                pts.append((cx + rr * math.cos(math.radians(a)), cy + rr * math.sin(math.radians(a))))
        return np.array(pts)
    lay = []
    for a in np.linspace(0, math.pi / 2, 8): lay.append((bev * (1 - math.sin(a)), z0 + bev * (1 - math.cos(a))))
    for a in np.linspace(0, math.pi / 2, 8): lay.append((bev * (1 - math.cos(a)), z0 + h - bev * (1 - math.sin(a))))
    X = np.array([loop(i)[:, 0] for i, _ in lay]); Y = np.array([loop(i)[:, 1] for i, _ in lay])
    Z = np.array([[z] * X.shape[1] for _, z in lay])
    c = np.zeros((1, X.shape[1]))
    X = np.vstack([c, X, c]); Y = np.vstack([c, Y, c]); Z = np.vstack([c + z0, Z, c + z0 + h])
    ob = mesh_from_grid(name, X, Y, Z); ob.data.materials.append(m)
    return ob


def crisp(ob):
    """大平面保持平：法线按面积加权，圆角的弧度不会洇到平面上去"""
    wn = ob.modifiers.new('wn', 'WEIGHTED_NORMAL'); wn.mode = 'FACE_AREA'; wn.weight = 100; wn.keep_sharp = True


# ---------- 四台设备：返回触控面 (z, r)，没有就 None ----------
def pod(body, R, HH, n, r_top, r_bot, cells, depth, foot):
    dark = body == 'midnight'
    attr_dark['knit'] = .22 if dark else .42
    fab = mat('knit', (.052, .057, .072) if dark else (.80, .795, .78), .82, spec=.25, sheen=.35 if dark else .1, attr='knit')
    glass = mat('glass', (.006, .006, .008) if dark else (.74, .74, .73), .16 if dark else .22, spec=.55, coat=.6)
    lip = mat('lip', (.02, .021, .026) if dark else (.62, .615, .60), .5)
    z0 = HH + foot
    _, zt, rt = revolve_knit('fabric', R, HH, n, r_top, r_bot, cells, depth, fab, z0)
    # 触控面：织网收口 → 一道细唇 → 略下陷、边缘带弧的玻璃盘
    rd = rt - .035
    lathe('lip', [(rt + .02, zt - .05), (rt + .005, zt - .002)] + fillet(rt - .004, zt - .002, rd, zt - .03), lip)
    lathe('disc', [(rd, zt - .045)] + [(rd - .02 * math.sin(a), zt - .045 + .018 * (1 - math.cos(a)) ) for a in np.linspace(0, math.pi / 2, 8)]
          + [(rd * k, zt - .027 + .006 * (1 - k * k)) for k in np.linspace(.96, .001, 24)], glass)
    lathe('foot', [(.001, 0), (r_bot + .02, 0), (r_bot + .03, .008), (r_bot + .03, foot + .03), (r_bot - .02, foot + .06)], lip)
    return zt - .024, rd


def homepod(body): return pod(body, .71, .825, 3.5, .455, .33, 104, .019, .022)
def mini(body): return pod(body, .489, .405, 2.35, .275, .20, 84, .016, .018)


def appletv(body):
    shell = mat('shell', (.012, .012, .013), .38, spec=.5)
    top = mat('top', (.008, .008, .009), .2, spec=.5, coat=.4)
    crisp(rounded_box('atv', .93, .93, .30, .19, .018, shell, z0=.012))
    crisp(rounded_box('atvtop', .93 - .05, .93 - .05, .004, .17, .001, top, z0=.311))
    led = bpy.data.materials.new('led'); led.use_nodes = True
    b = led.node_tree.nodes['Principled BSDF']; b.inputs['Emission Color'].default_value = (1, 1, 1, 1); b.inputs['Emission Strength'].default_value = 3
    bpy.ops.mesh.primitive_uv_sphere_add(radius=.0085, location=(.30, -.4655, .075)); bpy.context.object.data.materials.append(led)
    return None


def speaker(body):
    dark = body == 'midnight'
    cab = mat('cab', (.035, .037, .044) if dark else (.80, .79, .77), .42, spec=.4)
    ring = mat('ring', (.10, .105, .12) if dark else (.55, .55, .54), .3, metal=.8)
    cone = mat('cone', (.018, .019, .023) if dark else (.16, .16, .165), .55)
    rounded_box('cab', 1.06, .98, 1.72, .12, .03, cab, z0=.02)
    def driver(z, r):
        y = -.98 / 2
        pts = [(r + .035, 0), (r + .03, .012), (r, .014), (r - .012, .004), (r - .05, .016), (r - .09, .0), (r * .42, -.13), (r * .40, -.115), (r * .2, -.075), (.001, -.065)]
        ob = lathe('ring', pts[:4], ring); ob2 = lathe('cone', pts[3:], cone)
        for o in (ob, ob2):
            o.rotation_euler = (math.pi / 2, 0, 0); o.location = (0, y, z)
    # 单元凹进箱体：在前面板上挖洞太重，直接把前脸做成薄盘，内凹部分靠箱体前移的一层遮住
    for z, r in ((.64, .36), (1.32, .17)):
        cut = bpy.data.meshes.new('c'); bpy.ops.mesh.primitive_cylinder_add(vertices=128, radius=r + .012, depth=.6, location=(0, -.49, z), rotation=(math.pi / 2, 0, 0))
        c = bpy.context.object; c.hide_render = True; c.display_type = 'WIRE'
        md = bpy.data.objects['cab'].modifiers.new('b', 'BOOLEAN'); md.operation = 'DIFFERENCE'; md.object = c; md.solver = 'EXACT'
        driver(z, r)
    crisp(bpy.data.objects['cab'])
    return None


DEVICES = {'homepod': homepod, 'mini': mini, 'box': appletv, 'speaker': speaker}


def floor(sc):
    bpy.ops.mesh.primitive_plane_add(size=40, location=(0, 0, 0))
    p = bpy.context.object; p.is_shadow_catcher = True
    return p


def main():
    for name, build in DEVICES.items():
        if ONLY and name not in ONLY.split(','): continue
        for body in ('midnight', 'white'):
            if BODY and body != BODY: continue
            sc = reset(); cam = camera(sc); disc = build(body)
            bpy.context.view_layer.update()
            def uv(p):
                c = world_to_camera_view(sc, cam, Vector(p)); return [round(c.x, 5), round(1 - c.y, 5)]
            g = {'foot': uv((0, 0, 0))}
            if disc:
                z, r = disc
                c, e, f, b = uv((0, 0, z)), uv((r, 0, z)), uv((0, -r, z)), uv((0, r, z))
                g['disc'] = {'cx': c[0], 'cy': round((f[1] + b[1]) / 2, 5), 'rx': round(e[0] - c[0], 5), 'ry': round((f[1] - b[1]) / 2, 5)}
            json.dump({'frame': [FRAME_W, FRAME_H], **g}, open(os.path.join(OUT, f'{name}.json'), 'w'), indent=1)
            dark = body == 'midnight'

            # —— base：一块大顶光定形、左前一块柔光带出织网、背后两条弱光勾边
            fl = floor(sc)
            if dark:
                world(sc, .035)
                area(sc, (0, -.6, 5.2), (0, 0, .9), 3.4, 230)
                area(sc, (-3.6, -4.6, 2.6), (0, 0, .8), 2.6, 120)
                area(sc, (3.4, 2.8, 2.2), (0, 0, 1), 1.0, 60, sy=2.6)
                area(sc, (-3.4, 2.8, 2.2), (0, 0, 1), 1.0, 60, sy=2.6)
                area(sc, (0, 6.5, 2.6), (0, 0, 1.4), 5, 11, sy=.8)
            else:
                world(sc, .55)
                area(sc, (-.7, -1.0, 5.4), (0, 0, .7), 4.2, 205)
                area(sc, (-4.4, -4.6, 2.8), (0, 0, .8), 3.0, 62)
            sc.render.filepath = os.path.join(OUT, f'{name}-{body}-base.png')
            bpy.ops.render.render(write_still=True)

            # —— rim：只留左后方一盏
            for o in [o for o in sc.objects if o.type == 'LIGHT'] + [fl]: bpy.data.objects.remove(o, do_unlink=True)
            world(sc, 0)
            if 'led' in bpy.data.materials: bpy.data.materials['led'].node_tree.nodes['Principled BSDF'].inputs['Emission Strength'].default_value = 0
            area(sc, (-3.0, 1.55, 1.15), (0, 0, .85), 1.5, 330 if dark else 150, sy=2.6)
            sc.render.filepath = os.path.join(OUT, f'{name}-{body}-rim.png')
            bpy.ops.render.render(write_still=True)
            print('DONE', name, body, g, flush=True)


def icon():
    """应用图标：同一台 HomePod，织网放粗（缩到 48 px 还看得出是织物），取景框贴紧机身。"""
    sc = reset(); cam = camera(sc)
    sc.render.resolution_x = sc.render.resolution_y = int(opt('res', '640'))
    pod('white', .71, .80, 3.4, .455, .33, 60, .034, .022)
    aim = Vector((0, 0, .84)); cam.location = aim + Vector((0, -math.cos(ELEV), math.sin(ELEV))) * DIST
    cam.data.angle = 2 * math.atan(2.1 / 2 / DIST)
    g = bpy.data.materials['glass']; nt = g.node_tree; b = nt.nodes['Principled BSDF']      # 顶灯：左暖右冷，中间发白
    co = nt.nodes.new('ShaderNodeTexCoord'); sep = nt.nodes.new('ShaderNodeSeparateXYZ'); mr = nt.nodes.new('ShaderNodeMapRange'); ramp = nt.nodes.new('ShaderNodeValToRGB')
    mr.inputs['From Min'].default_value = -.42; mr.inputs['From Max'].default_value = .42
    e = ramp.color_ramp.elements; e[0].color = (1, .20, .05, 1); e[1].color = (.07, .17, 1, 1)
    m = ramp.color_ramp.elements.new(.5); m.color = (1, .80, .84, 1)
    nt.links.new(co.outputs['Object'], sep.inputs[0]); nt.links.new(sep.outputs['X'], mr.inputs['Value']); nt.links.new(mr.outputs['Result'], ramp.inputs['Fac']); nt.links.new(ramp.outputs['Color'], b.inputs['Emission Color'])
    b.inputs['Emission Strength'].default_value = 1.0; b.inputs['Base Color'].default_value = (.01, .01, .012, 1)
    floor(sc); world(sc, .06)
    area(sc, (0, -1.6, 5.2), (0, 0, .8), 3.0, 100)
    area(sc, (-.6, -6, 2.6), (0, 0, .8), 2.6, 40)
    area(sc, (-3.0, 1.2, 1.2), (0, 0, .85), 1.6, 250, sy=2.6, color=(1, .30, .10))
    area(sc, (3.0, 1.2, 1.2), (0, 0, .85), 1.6, 290, sy=2.6, color=(.12, .26, 1))
    sc.render.filepath = os.path.join(OUT, 'icon-pod.png')
    bpy.ops.render.render(write_still=True)
    print('DONE icon', flush=True)


icon() if '--icon' in argv else main()
