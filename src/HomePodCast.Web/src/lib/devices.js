// 设备实物图（tools/render 渲出来的）。每台两种机身：midnight 用在深色界面，white 用在浅色界面；
// base = 环境光下的本体 + 落在搁板上的影子；rim = 左后方一盏灯照出来的受光蒙版（右边那盏把它镜像着用）。
import geo from '../assets/devices/geometry.json';
const files = import.meta.glob('../assets/devices/*.webp', { eager: true, query: '?inline', import: 'default' });
const img = (n, b, k) => files[`../assets/devices/${n}-${b}-${k}.webp`];

export const FRAME = geo.frame;   // 取景框，毫米：四台设备同一个框、同一个比例，摆在一起就是真实的相对大小

// 这台设备画哪一件实物：宿主只分 Round / Box / Other，HomePod mini 从型号名里认
export function modelOf(d) {
  if (!d) return 'homepod';
  if (d.kind === 'Box') return 'box';
  if (d.kind === 'Other') return 'speaker';
  return /mini/i.test(d.model || '') ? 'mini' : 'homepod';
}
// 上台（连接后）时放大多少：小件给一点特写，不然摆在中央显得空
export const CLOSEUP = { homepod: 1, mini: 1.5, box: 1.5, speaker: .93 };
export const art = (m, dark) => { const b = dark ? 'midnight' : 'white'; return { base: img(m, b, 'base'), rim: img(m, b, 'rim') }; };
export const shape = (m) => geo[m];
