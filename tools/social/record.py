"""录说明页动图：python tools/social/record.py <HomePodCast.exe>  → docs/demo.webp
真程序的演示模式（假设备、离屏），深浅两套同时录，经 DevTools 逐帧取画面，再按时间戳重采样、并排合成。"""
import asyncio, base64, io, os, shutil, socket, subprocess, sys, tempfile, time
from PIL import Image, ImageDraw
from playwright.async_api import async_playwright
R = os.path.normpath(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..'))
EXE, FPS, LEN, W = os.path.abspath(sys.argv[1]), 25, 10.0, 420
ACTS = [(1.3, "document.querySelector('.pl').click()"), (8.7, "[...document.querySelectorAll('.quiet')][0].click()")]

def port():
    s = socket.socket(); s.bind(('127.0.0.1', 0)); p = s.getsockname()[1]; s.close(); return p

async def record(pw, theme):
    tmp = tempfile.mkdtemp(prefix='hpc-rec-'); n = port()
    proc = subprocess.Popen([EXE, '--ui-demo', '--offscreen', '--theme', theme, '--lang', 'en-US', '--devtools-port', str(n), '--demo-do', '40000:quit'], env=dict(os.environ, TEMP=tmp, TMP=tmp))
    try:
        for _ in range(60):
            try: b = await pw.chromium.connect_over_cdp(f'http://127.0.0.1:{n}'); break
            except Exception: await asyncio.sleep(.25)
        page = b.contexts[0].pages[0]; await page.wait_for_selector('.pl'); await page.add_style_tag(content='.line.tip{display:none!important}'); await asyncio.sleep(4.2)     # 等四台都到齐、扫描结束
        c = await b.contexts[0].new_cdp_session(page); shots = []
        async def ack(i):
            try: await c.send('Page.screencastFrameAck', {'sessionId': i})
            except Exception: pass          # 收尾时程序已经退出
        def got(e):
            shots.append((e['metadata']['timestamp'], e['data'])); asyncio.ensure_future(ack(e['sessionId']))
        c.on('Page.screencastFrame', got)
        await c.send('Page.startScreencast', {'format': 'jpeg', 'quality': 96, 'everyNthFrame': 1})
        t0 = time.time()
        for at, js in ACTS:
            await asyncio.sleep(max(0, t0 + at - time.time())); await page.evaluate(js)
        await asyncio.sleep(max(0, t0 + LEN + .2 - time.time())); await c.send('Page.stopScreencast')
        out, j = [], 0
        for i in range(int(LEN * FPS)):
            while j + 1 < len(shots) and shots[j + 1][0] <= t0 + i / FPS: j += 1
            out.append(shots[j][1])
        print(theme, len(shots), '帧，最长间隔 %.0f ms' % (1000 * max(b[0] - a[0] for a, b in zip(shots, shots[1:]))))
        return [Image.open(io.BytesIO(base64.b64decode(x))).convert('RGB') for x in out]
    finally:
        try: proc.wait(1)
        except Exception: proc.kill()
        shutil.rmtree(tmp, ignore_errors=True)

async def main():
    async with async_playwright() as pw: a, b = await asyncio.gather(record(pw, 'dark'), record(pw, 'light'))
    h = round(a[0].height * W / a[0].width); gap = 20
    m = Image.new('L', (W * 4, h * 4)); ImageDraw.Draw(m).rounded_rectangle((0, 0, W * 4 - 1, h * 4 - 1), 48, fill=255); m = m.resize((W, h), Image.LANCZOS)
    d = os.path.join(R, '.artifacts', 'frames'); shutil.rmtree(d, ignore_errors=True); os.makedirs(d)
    for i, (x, y) in enumerate(zip(a, b)):
        f = Image.new('RGBA', (W * 2 + gap, h), (0, 0, 0, 0))
        f.paste(x.resize((W, h), Image.LANCZOS), (0, 0), m); f.paste(y.resize((W, h), Image.LANCZOS), (W + gap, 0), m)
        f.save(f'{d}/{i:04}.png', compress_level=1)
    subprocess.run(['ffmpeg', '-y', '-v', 'error', '-framerate', str(FPS), '-i', f'{d}/%04d.png', '-c:v', 'libwebp_anim', '-pix_fmt', 'yuva420p', '-quality', '88', '-compression_level', '4', '-loop', '0', os.path.join(R, 'docs', 'demo.webp')], check=True)
    print('%.1f MB' % (os.path.getsize(os.path.join(R, 'docs', 'demo.webp')) / 1e6))
asyncio.run(main())
