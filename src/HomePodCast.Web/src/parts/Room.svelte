<script>
  // 房间：一面墙、一道搁板。声音就是照在墙上的光——左声道一盏暖的、右声道一盏冷的，藏在音箱背后两侧。
  //   推流中       光从音箱往外走：墙上离音箱越远的地方，亮度是越早之前的响度，所以每一拍都看得见它荡出去；
  //   已连接       两盏都关，只留一层中性的微光；
  //   配对 / 重连  微光一呼一吸；
  //   扫描中       一束光沿着搁板扫过去；
  //   空闲         比已连接更暗一档的微光，画完就停。
  // 颜色只在有声音时出现。大面积的暗渐变直接用 CSS 会出色带，所以在 WebGL 里算并加抖动；没有 WebGL 时退回 CSS 渐变。
  // WebGL 画在一张不上屏的画布上，再贴到页面这张 2D 画布：直接上屏的话，画面一静止（空闲、已连接），合成器会把它整块丢掉。
  import { onMount } from 'svelte';
  import { S } from '../lib/store.svelte.js';
  import { L, PERF, onFrame } from '../lib/level.js';
  import { G, BEAM, heroScale } from '../lib/stage.svelte.js';
  import { modelOf, shape, FRAME } from '../lib/devices.js';

  let cv = $state(), dead = $state(false);
  // 画布高度按 128 一档分配，只画露出来的那一截：舞台让位时高度逐帧在变，跟着重新分配缓冲会卡一下
  const tall = $derived(Math.ceil(G.edge / 128) * 128);
  const mode = $derived.by(() => {
    const s = S.session.state;
    if (s === 'Streaming') return 'live';
    if (s === 'Pairing' || s === 'Reconnecting') return 'pair';
    if (s === 'Connected' || s === 'Preempted') return 'on';
    return S.devices.scanning ? 'scan' : 'idle';
  });

  const VS = 'attribute vec2 a;void main(){gl_Position=vec4(a,0.,1.);}';
  const FS = `precision highp float;
uniform vec2 uRes;uniform float uDpr,uBack,uEdge,uCy,uHw,uHead,uDark,uAmb,uLive,uBx,uBa;uniform sampler2D uH;uniform vec3 uCL,uCR;
float hash(vec2 p){vec3 q=fract(vec3(p.xyx)*.1031);q+=dot(q,q.yzx+33.33);return fract((q.x+q.y)*q.z);}
vec2 at(float t){return texture2D(uH,vec2((uHead-t)/128.,.5)).rg;}
// 离音箱 d 像素处看到的是多久以前的响度；越远抹得越开，波前是柔的，不是一道圈
vec2 past(float d){float t=4.+min(d/250.,1.75)*60.,w=1.6+d*.012;return at(t)*.3+(at(t-w)+at(t+w))*.23+(at(t-w*2.)+at(t+w*2.))*.12;}
void main(){
  vec2 p=vec2(gl_FragCoord.x,uRes.y-gl_FragCoord.y)/uDpr;float W=uRes.x/uDpr;
  float tb=smoothstep(uBack-.8,uBack+.8,p.y);
  float dy=max(0.,p.y-uBack);
  vec2 q=vec2(p.x,mix(p.y,uBack-dy*1.15,tb));                 // 搁板像半哑光漆面：映出墙上的光，越靠前越散
  float refl=mix(1.,.62*exp(-dy/46.),tb);
  float cx=W*.5;
  float dl=length((q-vec2(cx-uHw,uCy))*vec2(1.,.94)),dr=length((q-vec2(cx+uHw,uCy))*vec2(1.,.94));
  float s=uDark>.5?96.:104.;
  float fl=pow(1.+dl*dl/(s*s),-1.25),fr=pow(1.+dr*dr/(s*s),-1.25);
  float il=past(dl).r*fl*uLive*refl,ir=past(dr).g*fr*uLive*refl;
  float amb=uAmb*pow(1.+dot(q-vec2(cx,uCy),q-vec2(cx,uCy))/(150.*150.),-1.1)*refl;
  float beam=uBa*exp(-(q.x-uBx)*(q.x-uBx)/4096.)*smoothstep(uBack-250.,uBack-10.,q.y)*refl;
  float vx=(p.x-cx)/W;
  // 窗口外圈还有 5 像素的窗框（拖边改大小用，纯底色）：墙和光都往左、右、上三边宽缓地收到底色，光不会在窗框上被齐刷刷切断
  float ed=min(p.x,W-p.x);
  float near=smoothstep(-24.,118.,ed)*smoothstep(-46.,64.,p.y);il*=near;ir*=near;
  float keep=smoothstep(-6.,104.,ed)*smoothstep(-10.,70.,p.y);
  vec3 bg=uDark>.5?vec3(14.,15.,18.)/255.:vec3(239.,238.,235.)/255.;
  vec3 c;
  if(uDark>.5){
    vec3 wall=mix(vec3(.050,.052,.061),vec3(.086,.089,.103),smoothstep(0.,uBack,p.y))*(1.-.75*vx*vx);
    vec3 desk=mix(vec3(.070,.072,.083),vec3(.108,.111,.126),smoothstep(uBack,uEdge,p.y))*(1.-.5*vx*vx);
    c=mix(bg,mix(wall,desk,tb),keep);
    vec3 lit=pow(uCL,vec3(1.55))*il*.78+pow(uCR,vec3(1.55))*ir*.78+vec3(1.,.985,.96)*(amb*.16+beam*.15);   // 暗处的光要更纯，不然发灰发褐
    c=c+(1.-c)*(1.-exp(-lit*1.1));
  }else{
    vec3 wall=mix(vec3(.945,.941,.932),vec3(.916,.911,.900),smoothstep(0.,uBack,p.y))*(1.-.10*vx*vx);
    vec3 desk=mix(vec3(.938,.934,.925),vec3(.972,.970,.964),smoothstep(uBack,uEdge,p.y));
    c=mix(bg,mix(wall,desk,tb),keep);
    c*=mix(vec3(1.),uCL,(1.-exp(-il*1.15))*.62);c*=mix(vec3(1.),uCR,(1.-exp(-ir*1.15))*.62);   // 白天的墙：光只是染上去，不提亮
    c+=(1.-c)*(amb*.55+beam*.75);
  }
  c+=(hash(gl_FragCoord.xy)+hash(gl_FragCoord.xy+17.3)-1.)*1.3/255.;
  gl_FragColor=vec4(c,1.);
}`;

  let src = null, ctx = null, gl = null, u = null, tex = null, off = null, dpr = 1;
  const hist = new Uint8Array(128 * 4);
  let head = 0, acc = 0, amb = 0, live = 0, phase = 0, quiet = 9;
  const NAMES = ['uRes', 'uDpr', 'uBack', 'uEdge', 'uCy', 'uHw', 'uHead', 'uDark', 'uAmb', 'uLive', 'uBx', 'uBa', 'uH', 'uCL', 'uCR'];

  function init() {
    src ??= document.createElement('canvas'); ctx ??= cv.getContext('2d', { alpha: false });
    gl = src.getContext('webgl', { alpha: false, antialias: false, depth: false, powerPreference: 'low-power' });
    if (!gl) { dead = true; PERF.soft = true; return; }
    const info = gl.getExtension('WEBGL_debug_renderer_info');
    PERF.soft = S.settings.softwareRendering || /basic render|swiftshader|llvmpipe|software/i.test(info ? gl.getParameter(info.UNMASKED_RENDERER_WEBGL) : '');
    const sh = (t, src) => { const o = gl.createShader(t); gl.shaderSource(o, src); gl.compileShader(o); if (!gl.getShaderParameter(o, gl.COMPILE_STATUS)) console.error(gl.getShaderInfoLog(o)); return o; };
    const pr = gl.createProgram();
    gl.attachShader(pr, sh(gl.VERTEX_SHADER, VS)); gl.attachShader(pr, sh(gl.FRAGMENT_SHADER, FS)); gl.linkProgram(pr);
    if (!gl.getProgramParameter(pr, gl.LINK_STATUS)) { gl = null; dead = true; return; }
    gl.useProgram(pr);
    gl.bindBuffer(gl.ARRAY_BUFFER, gl.createBuffer()); gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([-1, -1, 3, -1, -1, 3]), gl.STATIC_DRAW);
    const a = gl.getAttribLocation(pr, 'a'); gl.enableVertexAttribArray(a); gl.vertexAttribPointer(a, 2, gl.FLOAT, false, 0, 0);
    tex = gl.createTexture(); gl.bindTexture(gl.TEXTURE_2D, tex);
    gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, 128, 1, 0, gl.RGBA, gl.UNSIGNED_BYTE, hist);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR); gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.LINEAR);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.REPEAT); gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
    u = Object.fromEntries(NAMES.map((n) => [n, gl.getUniformLocation(pr, n)]));
    dead = false;
  }

  // 响度 → 亮度：均方根偏小、动态大，开方提亮轻的地方
  const glow = (v) => Math.min(255, Math.round(255 * Math.min(1, Math.pow(v, .8) * 1.45)));
  function rgb(name) { const m = getComputedStyle(cv).getPropertyValue(name).trim().split(/[\s,]+/).map(Number); return m.length === 3 ? m.map((x) => x / 255) : [1, 1, 1]; }
  let cl = [1, .62, .4], cr = [.5, .63, 1];

  function draw() {
    const m = modelOf(S.session.device), k = heroScale(m), b = shape(m).box, foot = shape(m).foot[1];
    const hh = (foot - b[1]) * FRAME[1] * k;
    const show = Math.min(src.height, Math.ceil(G.edge * dpr) + 2);   // 多画两行：放大时边上会和下一行混色
    gl.viewport(0, 0, src.width, src.height); gl.enable(gl.SCISSOR_TEST); gl.scissor(0, src.height - show, src.width, show);
    gl.uniform2f(u.uRes, src.width, src.height); gl.uniform1f(u.uDpr, dpr);
    gl.uniform1f(u.uBack, G.back); gl.uniform1f(u.uEdge, G.edge);
    gl.uniform1f(u.uCy, G.foot - Math.max(56, hh * .56)); gl.uniform1f(u.uHw, Math.max(46, (b[2] - b[0]) * FRAME[0] * k * .46));
    gl.uniform1f(u.uHead, head + acc * 60); gl.uniform1f(u.uDark, S.app.dark ? 1 : 0);
    gl.uniform1f(u.uAmb, amb); gl.uniform1f(u.uLive, live); gl.uniform1f(u.uBx, BEAM.x); gl.uniform1f(u.uBa, BEAM.a);
    gl.uniform3fv(u.uCL, cl); gl.uniform3fv(u.uCR, cr);
    gl.drawArrays(gl.TRIANGLES, 0, 3);
    ctx.drawImage(src, 0, 0, src.width, show, 0, 0, src.width, show);
  }

  function tick(dt) {
    if (!gl) return;
    const m = mode;
    // 响度按每秒 60 格记进环形纹理，墙上每一点按离音箱的距离回头取
    acc += dt;
    let wrote = false;
    while (acc >= 1 / 60) {
      acc -= 1 / 60; head = (head + 1) % 128;
      hist[head * 4] = glow(L.l); hist[head * 4 + 1] = glow(L.r); wrote = true;
    }
    if (wrote) gl.texSubImage2D(gl.TEXTURE_2D, 0, 0, 0, 128, 1, gl.RGBA, gl.UNSIGNED_BYTE, hist);
    const ease = (c, t, r) => c + (t - c) * (1 - Math.exp(-dt / r));
    live = ease(live, m === 'live' ? 1 : 0, m === 'live' ? .25 : .5);
    phase += dt;
    const want = m === 'on' ? .62 : m === 'pair' ? .55 + .4 * Math.sin(phase * 3.4) : m === 'live' ? .22 : .3;
    amb = ease(amb, want, .28);
    // 扫描：2.6 秒走一趟，两头淡入淡出
    if (m === 'scan') { const p = (phase / 2.6) % 1; BEAM.x = -70 + (G.w + 140) * p; BEAM.a = ease(BEAM.a, 1, .3); }
    else BEAM.a = ease(BEAM.a, 0, .22);
    draw();
    const still = (m === 'idle' || m === 'on') && Math.abs(amb - want) < .003 && live < .003 && BEAM.a < .003;
    quiet = still ? quiet + dt : 0;
    if (quiet > .2) { BEAM.a = 0; off?.(); off = null; }
  }
  const wake = () => { quiet = 0; if (!off && gl) off = onFrame(tick); };

  function fit() {
    if (!gl) return;
    dpr = PERF.soft ? .5 : Math.min(1.5, devicePixelRatio || 1);      // 全是柔和的渐变，1.5 倍就够细，省一半像素；处理器画的时候半倍
    cv.width = src.width = Math.round(cv.clientWidth * dpr); cv.height = src.height = Math.round(cv.clientHeight * dpr);
    draw(); wake();
  }
  onMount(() => {
    init();
    const ro = new ResizeObserver(fit); ro.observe(cv);
    const lost = (e) => { e.preventDefault(); off?.(); off = null; gl = null; }, back = () => { init(); fit(); };
    src.addEventListener('webglcontextlost', lost); src.addEventListener('webglcontextrestored', back);
    const vis = () => { if (!document.hidden) wake(); };      // 从托盘回来：静止的状态也补画一帧
    document.addEventListener('visibilitychange', vis);
    return () => { ro.disconnect(); off?.(); off = null; document.removeEventListener('visibilitychange', vis); };
  });
  $effect(() => {
    mode; S.app.dark; G.edge; G.w; S.session.device?.id;
    if (cv) queueMicrotask(() => { cl = rgb('--lch'); cr = rgb('--rch'); wake(); });
  });
</script>

<canvas class="room" class:dead bind:this={cv} style:height="{tall}px" aria-hidden="true"></canvas>

<style>
  .room { position: absolute; left: 0; top: 0; width: 100%; display: block; pointer-events: none; }
  .room.dead { background: linear-gradient(var(--bg), var(--card)); }
</style>
