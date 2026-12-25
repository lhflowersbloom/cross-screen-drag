# SeamDrag

让 Windows 11 窗口跨屏拖动时保持相同的物理大小，减少中缝处的缩放和跳动。

适合左右相邻、尺寸相同、缩放比例不同的双屏，例如 27 英寸 4K（150%）和 2K（100%）。

## 使用

安装 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)，在项目目录双击 `run-prototype.cmd` 启动。运行 `publish.cmd` 可生成单文件版，运行时需要 .NET 10 桌面运行时（x64）。

- 双击托盘图标校准屏幕高度差、边框间距或排除应用；右键可暂停、设置登录启动或退出。
- 松手时若窗口横跨两屏，会贴到窗口中心所在的一侧。拖动管理员窗口需要以管理员身份运行 SeamDrag。
- `Esc` 取消拖动，`Ctrl + Alt + Shift + Q` 紧急恢复并退出。
