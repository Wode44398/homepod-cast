// 把节点挪到界面根（.hpc）底下：液滴菜单的玻璃要平铺在一个不透明的大容器里，
// 中间不能隔着卡片、滚动区这类会圈住它的父级（bridge 的 MorphMenu 的挂载要求）。
export function portal(node, target = '.hpc') {
  (typeof target === 'string' ? document.querySelector(target) : target)?.appendChild(node);
  return { destroy() { node.remove(); } };
}
