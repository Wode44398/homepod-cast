// 把 src/ 打成单个 dist/index.html（脚本、样式、玻璃贴图全部内联），由 HomePodCast.App 嵌进 exe、交给 WebView2 显示；
// 这份文件直接用浏览器打开也能看（没有宿主时自动接假后端，见 src/lib/mock.js）。
//
// 工具链不在本仓库里装：Vite + Svelte 用 bridge 前端（claude-bridge/web）现成的 node_modules，
// 液态玻璃组件也直接引用它的正式版源码（@web/components/ios27、@web/lib/liquid），不复制、不仿写。
// bridge 仓库不在默认位置时设环境变量 BRIDGE_WEB 指到它的 web 目录。
//
//   node build.mjs                 → dist/index.html
//   node build.mjs --out <目录>    → <目录>/index.html
//   node build.mjs --debug         → 不压缩
import { readFileSync, writeFileSync, rmSync, mkdirSync, existsSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const HERE = dirname(fileURLToPath(import.meta.url));
const WEB = resolve(process.env.BRIDGE_WEB || ['%USERPROFILE%/claude-bridge/web', join(HERE, '../../../bridge/web')].find((p) => existsSync(p)) || join(HERE, '../../../bridge/web'));
const args = process.argv.slice(2);
const opt = (n, d) => { const i = args.indexOf('--' + n); return i >= 0 ? args[i + 1] : d; };
const OUT = resolve(HERE, opt('out', 'dist'));
const debug = args.includes('--debug');
const norm = (p) => p.replace(/\\/g, '/');
const importWeb = (rel) => import(pathToFileURL(join(WEB, 'node_modules', rel)).href);

if (!existsSync(join(WEB, 'node_modules', 'vite'))) {
  console.error(`找不到 bridge 前端的工具链：${join(WEB, 'node_modules')}（设 BRIDGE_WEB 指到 claude-bridge/web）`);
  process.exit(2);
}

// bridge 组件里三处和 bridge 整站绑在一起的引用，换成本工程的小垫片（src/shims）：
//   lib/dragdrop.svelte.js（只用到 haptic）、lib/nav.js（只用到 pushBackLayer）、lib/symbolTable.svelte.js（符号字形表）
function shims() {
  const map = new Map([
    ['src/lib/dragdrop.svelte.js', 'dragdrop.js'],
    ['src/lib/nav.js', 'nav.js'],
    ['src/lib/symbolTable.svelte.js', 'symbolTable.js'],
  ].map(([from, to]) => [norm(join(WEB, from)).toLowerCase(), join(HERE, 'src/shims', to)]));
  return {
    name: 'hpc-shims', enforce: 'pre',
    async resolveId(id, importer, opts) {
      if (!importer || !/(dragdrop\.svelte|nav|symbolTable\.svelte)\.js$/.test(id)) return null;
      const r = await this.resolve(id, importer, { ...opts, skipSelf: true });
      return (r && map.get(norm(r.id).toLowerCase())) || null;
    },
  };
}

// 符号字形只带用到的几枚（bridge 的整张表 96 KB）：虚拟模块 virtual:hpc-sf
function sfSubset() {
  const NAMES = ['xmark', 'chevron.backward', 'checkmark'];
  const ID = '\0virtual:hpc-sf';
  return {
    name: 'hpc-sf-subset',
    resolveId(id) { return id === 'virtual:hpc-sf' ? ID : null; },
    async load(id) {
      if (id !== ID) return null;
      const { SF } = await import(pathToFileURL(join(WEB, 'src/visuals/modules/sf-symbols.js')).href);
      const pick = {};
      for (const k of Object.keys(SF)) if (NAMES.includes(k.split('@')[0])) pick[k] = SF[k];
      return `export const SF = ${JSON.stringify(pick)};`;
    },
  };
}

// 本工程的 src/ 不在任何 node_modules 之上：裸模块名（svelte……）当成从 bridge 的 web/src 里引用来解析
function resolveFromWeb() {
  const webN = norm(WEB);
  return {
    name: 'hpc-resolve-from-web', enforce: 'pre',
    async resolveId(id, importer, opts) {
      if (!importer || id.startsWith('\0') || id.startsWith('.') || id.startsWith('/') || /^[A-Za-z]:/.test(id) || id.startsWith('@web/') || id.startsWith('@/') || id.startsWith('virtual:')) return null;
      if (norm(importer).startsWith(webN)) return null;
      return this.resolve(id, join(WEB, 'src/main.js'), { ...opts, skipSelf: true });
    },
  };
}

const { build } = await importWeb('vite/dist/node/index.js');
const { svelte, vitePreprocess } = await importWeb('@sveltejs/vite-plugin-svelte/src/index.js');

const tmp = join(HERE, '.build');
rmSync(tmp, { recursive: true, force: true });
mkdirSync(tmp, { recursive: true });
try {
  await build({
    configFile: false, root: join(HERE, 'src'), publicDir: false, logLevel: 'warn',
    resolve: { alias: { '@web': join(WEB, 'src'), '@': join(HERE, 'src') }, dedupe: ['svelte'] },
    plugins: [sfSubset(), shims(), resolveFromWeb(), svelte({ configFile: false, preprocess: vitePreprocess(), compilerOptions: { dev: false } })],
    build: {
      outDir: tmp, emptyOutDir: false, minify: !debug, target: 'es2022',
      cssMinify: false,   // 同 bridge：压缩会删掉 filter 多函数之间的空格，backdrop-filter 整条失效
      assetsInlineLimit: 1e9, cssCodeSplit: false, copyPublicDir: false, reportCompressedSize: false,
      lib: { entry: join(HERE, 'src/main.js'), formats: ['iife'], name: 'HomePodCastUI', fileName: () => 'app.js', cssFileName: 'app' },
    },
  });
  const js = readFileSync(join(tmp, 'app.js'), 'utf8').replace(/<\/script/gi, '<\\/script').replace(/<!--/g, '<\\!--');
  const css = existsSync(join(tmp, 'app.css')) ? readFileSync(join(tmp, 'app.css'), 'utf8') : '';
  // 首帧底色：脚本跑起来之前窗口就该是墙的颜色，不闪白。?theme= 优先，其次跟系统。
  const boot = `(function(){var q=new URLSearchParams(location.search).get('theme');var d=q?q==='dark':matchMedia('(prefers-color-scheme: dark)').matches;document.documentElement.className=d?'dark':'';})();`;
  const html = `<!doctype html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<meta name="color-scheme" content="dark light">
<title>HomePod Cast</title>
<script>${boot}</script>
<style>html{background:#efeeeb}html.dark{background:#0e0f12}html,body{margin:0;height:100%;overflow:hidden}</style>
<style>${css}</style>
</head>
<body>
<div id="app"></div>
<script>${js}</script>
</body>
</html>
`;
  mkdirSync(OUT, { recursive: true });
  writeFileSync(join(OUT, 'index.html'), html);
  console.log(`${join(OUT, 'index.html')}  ${(html.length / 1024).toFixed(0)} KB`);
} finally {
  rmSync(tmp, { recursive: true, force: true });
}
