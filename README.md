# CrossScreenDrag

Windows 11 轻量级后台小工具原型，用于解决**相同物理尺寸、不同分辨率 / DPI 缩放双屏**（例如 27 寸 4K `150%` + 27 寸 2K `100%`）下，拖动窗口跨过屏幕中缝时**窗口一半大一半小、过中线突然缩放跳变、以及鼠标跨缝垂直错位/上下角挡墙**的问题，提供接近 Linux Wayland 的无缝跨屏拖动体验。

## 核心原理（Ghost Drag Proxy）

1. **统一逻辑物理坐标系**：启用 `DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2`，将两块物理尺寸相同的屏幕映射为连续对齐的 `5120×1440` 逻辑物理空间，自动消除分辨率缩放比差异与垂直像素偏移（如右屏 `Y=405`）。
2. **DWM 实时硬件双屏切片合成**：
   - 在左、右两屏各预创建一块静止不动的透明穿透玻璃画布（`WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST | WS_EX_NOACTIVATE` + `DwmExtendFrameIntoClientArea(-1)`），拖动期间零窗口 Resize。
   - 窗口触及中缝时，将真实窗口临时设为 `WS_EX_LAYERED` + `Alpha = 1`（肉眼不可见，且不中断系统原生拖动循环，同时 `DwmRegisterThumbnail` 仍以 100% 不透明实时硬件渲染源窗口表面）。
   - 按左屏 / 右屏各自的物理像素比例实时切分并渲染两半缩略图，使骑在中缝上的窗口左右两半物理尺寸 100% 齐平。
3. **鼠标跨缝水平对齐补偿**：拖动跨过中缝时自动补偿两屏垂直物理高度差，并消除高分屏上下角跨屏隐形挡墙。
4. **松手精准落位**：在 `EVENT_SYSTEM_MOVESIZEEND` 触发时，以两阶段 `SetWindowPos` 将真实窗口一步到位落到目标屏幕对应物理坐标与尺寸，等待 `DwmFlush` 后恢复不透明并撤除覆盖层，实现零闪烁交接。
5. **安全恢复机制**：
   - 全局紧急退出热键：**`Ctrl + Alt + Shift + Q`**（立刻恢复所有被修改的窗口并退出）；
   - 内置 `Esc` 取消拖动兼容、鼠标松开看门狗（防漏事件）、`Ctrl+C` / 进程退出 / 未捕获异常钩子兜底。

## 目录结构

- `CrossScreenDrag/`：第 2 步实时跨屏无缝拖动原型（主力程序）
- `Step1Verify/`：第 1 步 Windows 11 DWM 底层可行性验证工具（对比 `DWMWA_CLOAK`、`WS_EX_LAYERED`、`PrintWindow` 等方案）
- `run-prototype.cmd`：一键启动 `CrossScreenDrag` 后台原型
- `run-step1.cmd`：一键启动 `Step1Verify` 验证工具

## 运行方式

需要已安装 [.NET 10 SDK](https://dotnet.microsoft.com/)（Windows 11）：

```powershell
# 编译并运行跨屏无缝拖动原型
dotnet run --project .\CrossScreenDrag\CrossScreenDrag.csproj

# 或运行端到端自动化自检（不修改用户现有窗口）
dotnet run --project .\CrossScreenDrag\CrossScreenDrag.csproj -- --self-test
```

> 提示：如需接管以**管理员身份**运行的窗口（受 Windows UIPI 权限隔离限制），请以管理员身份运行本程序。
