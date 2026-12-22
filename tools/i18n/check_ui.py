"""英文界面逐屏核对：python tools/i18n/check_ui.py <HomePodCast.exe>
真程序的演示模式（假设备、离屏）逐个状态走一遍，页面上看得见的文字、提示、读屏标签里有中文就报错退出。"""
import asyncio, os, shutil, socket, subprocess, sys, tempfile
from playwright.async_api import async_playwright
SCAN = r"""() => { const re=/[\u3000-\u303f\u4e00-\u9fff\uff00-\uffef]/, out=[]; let n=0;
 const w=document.createTreeWalker(document.body,NodeFilter.SHOW_TEXT); while(w.nextNode()){const p=w.currentNode.parentElement; if(!p||['SCRIPT','STYLE'].includes(p.tagName))continue; const t=w.currentNode.data.trim(); if(t){n++; if(re.test(t)&&t!=='中文')out.push(t)}}
 for(const e of document.querySelectorAll('[title],[aria-label],[aria-valuetext],[placeholder]'))for(const a of ['title','aria-label','aria-valuetext','placeholder']){const t=e.getAttribute(a); if(t){n++; if(re.test(t))out.push(a+': '+t)}}
 return [n,out,document.documentElement.lang]}"""
async def main():
    s = socket.socket(); s.bind(('127.0.0.1', 0)); port = s.getsockname()[1]; s.close(); tmp = tempfile.mkdtemp(prefix='hpc-i18n-'); bad = 0
    proc = subprocess.Popen([os.path.abspath(sys.argv[1]), '--ui-demo', '--offscreen', '--lang', 'en-US', '--devtools-port', str(port), '--demo-do', '50000:quit'], env=dict(os.environ, TEMP=tmp, TMP=tmp))
    try:
        async with async_playwright() as pw:
            for _ in range(60):
                try: b = await pw.chromium.connect_over_cdp(f'http://127.0.0.1:{port}'); break
                except Exception: await asyncio.sleep(.25)
            p = b.contexts[0].pages[0]; await p.wait_for_selector('.pl')
            async def step(name, js=None, wait=.7):
                nonlocal bad
                if js: await p.evaluate(js)
                await asyncio.sleep(wait); n, out, lang = await p.evaluate(SCAN); bad += len(out)
                print(('OK  ' if not out else 'BAD ') + f'{name}: {n} 处文字 {lang}', out[:6] if out else '')
            await step('扫描中', wait=.2)
            await step('设备列表', wait=3.6)
            await step('连不上的原因', "document.querySelectorAll('.pl')[2].click()")
            await step('配对中', "document.querySelectorAll('.pl')[0].click()", .3)
            await step('推流中', wait=4)
            await step('校准面板', "document.querySelector('.cal').click()")
            await step('校准进行中', "document.querySelector('.panel .accent').click()", .5)
            await step('校准结果', "0", 2.2)
            await step('校准详情', "document.querySelector('.cal')?.click()")
            radio = lambda t: f"[...document.querySelectorAll('[role=radio]')].find(b=>b.innerText.trim().startsWith('{t}')).click()"
            await step('最低延迟档', radio('Extreme'), 2.5)
            await step('音源：设备', radio('Device'))
            await step('音源菜单', "document.querySelector('.one .pick').click()")
            await p.keyboard.press('Escape')
            await step('音源：应用', radio('App'))
            await step('音源菜单（应用）', "document.querySelector('.one .pick').click()")
            await p.keyboard.press('Escape')
            await step('静音', "document.querySelector('.mute').click()")
            await step('诊断', "document.querySelector('button.diag').click()", 1.8)
            await step('诊断导出', "document.querySelector('.exb').click()", 2.2)
            await p.keyboard.press('Escape'); await asyncio.sleep(.8)
            await step('设置', "document.querySelector('.gear').click()", 1)
            await step('录快捷键', "document.querySelector('.hk').click()")
    finally:
        proc.kill(); shutil.rmtree(tmp, ignore_errors=True)
    print('发现中文' if bad else '全部是英文'); sys.exit(1 if bad else 0)
asyncio.run(main())
