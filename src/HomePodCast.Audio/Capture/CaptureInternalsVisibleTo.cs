using System.Runtime.CompilerServices;

// tools/capture-probe 是 WASAPI 采集这块唯一的验证手段（Core.Tests 是 net10.0，
// 跑不了 Windows 专属 COM）。它需要用 Capture.Interop 里的渲染接口自己放一段测试音，
// 才能端到端验证"float32 数据路径 + 峰值电平"是对的 —— 光靠捕获空系统只能拿到一串零。
//
// 只开给这一个开发期工具；产品代码不靠 internal 通道。
[assembly: InternalsVisibleTo("capture-probe")]
