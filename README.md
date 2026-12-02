# Godot 粒子水

用 Godot 4.7.2 .NET 的 RenderingDevice 在 GPU 上模拟 2,400 颗水粒子。相邻水滴可以靠拢、形成液桥并合并。水面由邻域粒子的三维密度场重建。切到粒子视图，可以逐帧比较同一次溃坝或方块入水。

![双滴相碰时形成液桥的实机慢放](docs/liquid-bridge.gif)

[Windows x64 试玩包](https://github.com/ReedZhu37/godot-particle-water/releases/download/v0.1.0/DamBreak-Windows-x64.zip) · [完整实机视频](https://github.com/ReedZhu37/godot-particle-water/releases/download/v0.1.0/liquid-bridge-demo.mp4)

## 运行

安装 Godot 4.7.2 .NET 和支持构建 net8.0 的 .NET SDK。用编辑器导入根目录的 `project.godot`，等待着色器导入完成，按 F5。项目使用 Forward+、C# 和 GLSL 计算着色器。

| 操作 | 按键 |
| --- | --- |
| 准备两团水，观察接触与液桥形成 | C，然后按空格释放，或按 N 单步 |
| 开闸、暂停、继续 | 空格 |
| 切换水面和粒子视图 | V |
| 切换为一箱静水 | T |
| 选择泡沫、松木或钢块 | 1、2、3 |
| 投掷方块 | B，或左键点击水箱选点 |
| 恢复初始水柱 | R |
| 旋转、缩放 | 右键拖动、滚轮 |

已在 Apple M5 上通过 Metal 和 Vulkan 的溃坝、液桥形成与断开、方块沉浮及遮挡测试。Windows x64 使用官方 .NET 模板导出，尚待 Windows 真机验证。[求解器、水面重建与验证命令](README.txt)
