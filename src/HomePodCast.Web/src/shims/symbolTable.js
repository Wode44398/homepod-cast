// bridge 的 lib/symbolTable.svelte.js 懒加载整张符号字形表；这里只带 bridge 组件自己写死要用的三枚
// （表单页的 ✕、返回 ‹、菜单的 ✓），由 build.mjs 的 virtual:hpc-sf 在打包时从 bridge 那张表里摘出来。
// 本工程自己的图标全部是 src/lib/icons.js 里的线稿，不走这张表。
import { SF } from 'virtual:hpc-sf';
export const symTable = () => SF;
