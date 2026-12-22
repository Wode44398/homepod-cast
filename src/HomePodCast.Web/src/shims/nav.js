// bridge 的 lib/nav.js 管整站的「系统返回」栈；液滴菜单展开时往里登记一层。
// 这里没有系统返回键：Esc 由菜单自己和 App.svelte 处理。返回值是「撤掉这一层」的函数。
export function pushBackLayer() { return () => {}; }
