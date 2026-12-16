# Godot 粒子水

在 Godot 4.7.2 .NET 中用 GPU 实时模拟边长 6.4 的立方水槽。当前源码的项目版本为 **0.4.1**。启动后，默认以 PBF 在 90 Hz 固定步推进 **76,800 颗清水粒子**，初始间距为 **0.08**，并显示带水纹的连续水面。可以搅水、追加水团、拖动刚体和倾斜玻璃缸。

![通过鼠标放入一团水后，水团下落并在立方水池中溅起水花](docs/cube-pour.gif)

## 快速开始

Windows 试玩包请先完整解压，再双击文件夹里的 `DamBreak.exe`。运行时请保留同目录下的 `.pck` 和数据文件夹。

从源码运行时，先安装 Godot 4.7.2 .NET 和 .NET 8 SDK。用编辑器打开根目录的 `project.godot`，等待着色器导入完成后按 **F5**。项目使用 Forward+、C# 和 GLSL 计算着色器，Windows 默认使用 Direct3D 12。

默认场景使用浅灰色盒室内景，可在 `Tank.tscn` 的 `BoxInterior` 节点中调整。

按 **Home** 或点画面右侧的悬浮按钮打开水流控制台。按 **F** 旋转玻璃缸，按 **V** 切换水面和粒子视图，按 **H** 切换动画和自然着色。在 Home 里选择「命令」，输入 `water debug status` 可查看求解器、粒子数、步数和模拟时间；按 Esc 回到首页。

在「视觉 → 像素化后处理」可开关全屏像素化，或输入 `water visual set pixelation 0` 关闭、设为 `1` 开启。启动时默认开启。

[下载 v0.4.0 Windows x64 试玩包](https://github.com/ReedZhu37/godot-particle-water/releases/download/v0.4.0/DamBreak-Windows-x64.zip) · [v0.4.0 发布记录和实机演示](https://github.com/ReedZhu37/godot-particle-water/releases/tag/v0.4.0)

## 实时性能

2026 年 12 月 8 日在 RTX 5080 Laptop GPU 上实测，使用默认清水、完整水槽和 60 FPS 上限。每档内部渲染分辨率都测了静置、每秒自转一圈、±75° 快速摇摆，以及快转、摇摆和刚体入水叠加工况。

| 内部渲染分辨率 | 最慢工况的平均 FPS | 超过 33.33 ms 的帧数（四组合计） |
| --- | ---: | ---: |
| 1120 × 700 | 60.00 | 0 |
| 1920 × 1080 | 60.00 | 0 |
| 2560 × 1440 | 58.99 | 2 |
| 3840 × 2160 | 56.75 | 4 |

1120 × 700 和 1080p 的四个工况都跑满了 60 FPS。用 `--measure-motion` 复测，追加 `--motion-render=1920x1080` 可固定并校验实际内部渲染尺寸。粒子档位通过 `water debug set resolution` 独立设置。 [完整命令、帧耗时和模拟速度](docs/runtime-motion-test.md)

## 水面与飞溅

下方是早期窄水槽的分辨率和飞滴对照。水面与粒子视图可用于逐帧比较同一次飞溅。

![相同机位与裁切下的飞溅对比](docs/droplet-resolution.png)

水团入池后，飞离水面的单颗水滴会逐渐缩小，回到水面时再融入浪尖。下图是同一次入水的慢放，左侧为原尺寸，右侧为默认飞滴效果。

![水团入池后的孤立飞滴，逐帧对照](docs/spray-comparison.gif)

浪尖的水片按邻近粒子的分布和速度差重建。四面玻璃和缸底对近壁水粒子施加短程吸引与沿壁阻尼。下图左、中两幅使用同一份粒子快照，右图显示了启用玻璃作用后的飞溅。

![浪尖重建与玻璃近壁作用的实机对比](docs/wave-rim.png)

![双滴相碰时形成液桥的实机慢放](docs/liquid-bridge.gif)

### 动画水面

动画水面使用 Hazel Stagner 为《Spirit Crossing》绘制的平铺水纹遮罩。用 `water visual set surface_strokes 0.5` 可调淡纹路，设为 `0` 可关闭。 [作者的制作笔记](https://hazelstagner.gay/2025/03/21/spirit-crossing-ocean-shader/) · [原始 PNG](https://hazelstagner.gay/wp-content/uploads/2025/03/T_WaterWaves_M.png)

水面用不同速度采样两层水纹，用正弦和余弦轻微扭曲采样位置，再用闪光遮罩选择局部亮线。斜视时按水面切平面估算像素覆盖范围，做各向异性过滤。动画使用本项目的 `Shaders/WaterShimmer.tres` 曲线，暂停模拟会停在当前相位。[作者展示的闪光遮罩](https://hazelstagner.gay/wp-content/uploads/2025/03/T_SparkleMask_M.png)

![松木入水第 96 步的分层着色对照，右侧是原始像素两倍放大](docs/pine-096-surface-detail.png)

从「视觉 → 水面风格」或按 **H** 可切换自然和动画着色。暂停后仍可切换，用同一帧观察薄水片、飞滴和水下方块。

![同一帧左为自然水、右为动画水，上为溃坝浪尖、下为松木入水](docs/toon-water.png)

[查看溃坝与松木入水的同帧慢放](docs/toon-water.gif)。要重新采样，构建并导入项目后，运行 Godot 时传入 `--path . -- --verify-toon --surface-frames=目录`。验证会比较切换前后的粒子、湿区和空区，并在指定目录保存两种水面风格的配对帧。

## 实验与复现

### 粒子密度对照

在同一个 6.4 × 1.92 × 1.28 水槽里，把半径 0.32 的水团投入深 0.24 的浅水。基线沿槽宽取 80 个粒子间距，对照取 425 个，对齐 [SPH_Project 的 final_scene0](https://github.com/jason-huang03/SPH_Project/blob/2a97e63dab680a2ee40b6a96b0f135062c6b1aaf/data/scenes/final_scene0.json) 的宽度采样比例。两组使用相同的机位、清水预设和 PBF 每子步三轮约束。水面重建保持每个粒子间距三个体素，随粒子一起加密。

![相同模拟时间下的水团入池，左为 80 格，中为 425 格，右为 425 格加五个物理子步](docs/density-trial.png)

[查看三组入水慢放](docs/density-trial.gif)。用 Godot 运行时传入 `--path . -- --study-density --surface-frames=输出目录` 可导出 425 格对照。追加 `--baseline` 导出 80 格基线，或追加 `--short-step` 导出 425 格五子步。三组每隔 2/90 秒采样一次，各输出 31 帧。

要测实时播放，运行 `--path . --resolution 1120x700 --max-fps 60 --disable-vsync -- --measure-density`。此命令先预热，再测四次默认开场。末尾追加 `--study-density` 可测同机位窄槽，也可搭配 `--baseline` 或 `--short-step`。输出的 `p95_ms` 是第 95 百分位帧间隔，`sim_speed` 是每秒现实时间推进的模拟秒数。计时期间使用正常播放调度，不导出图片。

### 松木入水对照

运行 Godot 时传入 `-- --study-water-entry --surface-frames=<输出目录>` 可复现同一次投放。每个采样步分别保存粒子、基础卡通水面、开启白纹和高光的水面，并在控制台输出方块中心高度、竖向速度和估算浸没比例。切换显示前后会核对粒子与方块状态。

![松木入水第 72、84、96 步的三种显示模式](docs/pine-entry-study.png)

[松木入水慢放](docs/pine-entry-ejecta-side.gif) · [俯视慢放](docs/pine-entry-ejecta-top.gif)。左侧保留上一版薄片重建，右侧开启碰撞区的二次水粒子。两侧共用完全相同的主粒子轨迹、木块姿态、材质和镜头。慢放取第 72～164 步，每步一帧，按原速的 1/4.5 播放。

快速下沉的木块附近，向外运动的表层水会产生二次粒子，起飞速度取决于接触位置、水流和木块转动。二次粒子随重力和阻力运动，彼此接近且速度相近时画成水片，拉开后变为水滴。它们进入同一个水面密度场，不反馈到主水体压力或木块。此处借鉴了 [Roy 等人对碰撞区局部上采样的研究](https://profs.etsmtl.ca/epaquette/research/Papers/Roy.2020/)。

参数 `entry_sheet` 默认为 1，设为 0 可关闭二次水粒子的显示。传入 `-- --study-water-entry --entry-slowmo --surface-frames=<输出目录>` 可导出对照帧。程序记录第 108 步在原有天空背景上看到的水像素数（隔一个像素采样），同时核对主模拟快照、GPU 视口耗时与双滴分离。

浪尖细节默认开启。它在水面重建时收细运动中的浪尖和飞滴。用 `water visual set crest_detail 0` 可关闭，传入 `-- --study-water-entry --crest-compare --surface-frames=<输出目录>` 可逐帧导出开关对照并检查物理快照一致。

## 交互与控制

Home 首页将视觉、物理、场景、交互、调试和命令排成两列三行，标题栏显示运行状态和模拟时间。鼠标悬停时入口轻微上浮，点击进入。画面右侧的悬浮按钮可以拖动，下次启动会记住位置。再次点按按钮或点击菜单外可收起控制台。

| 功能区 | 文字命令入口 | 主要内容 |
| --- | --- | --- |
| 视觉 | `water visual` | 水面与粒子视图、分屏、粒子着色和水面外观 |
| 物理 | `water physics` | 液体预设、重力、黏性、贴壁、玻璃摩擦试验和方块物性 |
| 场景 | `water scene` | 开场落水、静水、双滴、玻璃挂壁和场景重置 |
| 交互 | `water interact` | 搅水、加水、方块投掷和道具放置，玻璃缸旋转在悬浮菜单中 |
| 调试 | `water debug` | 播放、暂停、单步、粒子计数、求解器和求解参数 |

| 操作 | 按键 |
| --- | --- |
| 准备两团水，观察接触与液桥形成 | C，然后按空格播放，或按 N 单步 |
| 搅水 | 「交互 → 搅水」，在水槽内按住左键拖动，Esc 退出 |
| 在当前水槽加入一团水 | G 或「交互 → 加水团」，左键放置，Esc 或 G 结束 |
| 持续加水 | 选择「交互 → 持续加水」，在水槽内按住左键注水，拖动可移动出水口，松开即停。再次选择可关闭工具 |
| 暂停或继续 | 空格 |
| 切换水面和粒子视图 | V |
| 切换自然和动画水面 | H |
| 分屏对比 | Home → 视觉 → 分屏对比，左右拖动分割线，Esc 退出 |
| 切换为一箱静水 | T |
| 对照玻璃挂壁 | 「场景 → 玻璃挂壁试验」或 `water scene wall` |
| 选择泡沫、松木或钢块 | 1、2、3 |
| 在鼠标处放置方块 | B 显示预览，左键确认，Esc 取消 |
| 在鼠标处放置橡胶鸭 | D 或「交互 → 橡胶鸭」显示预览，左键确认，Esc 取消 |
| 在鼠标处放置游泳圈 | S 或「交互 → 游泳圈」显示预览，左键确认，Esc 取消 |
| 拉动已放入的方块 | 左键按住表面并拖动，松手释放 |
| 重置当前场景 | R，保留当时的播放或暂停状态 |
| 旋转玻璃缸 | F 或「交互 → 旋转缸」，左键拖动倾斜，Shift + 左键横拖绕竖轴转动，Esc 退出并保留角度 |
| 摆正玻璃缸 | 「交互 → 摆正」，保留模拟进度 |
| 旋转相机、缩放 | 右键拖动、滚轮 |
| 打开或关闭 LimboConsole | Esc 下方的反引号键 |

持续加水时，圆环标出水槽内的出水位置，并随鼠标移动。也可在文字控制台输入 `water interact stream`，再次输入即可关闭工具。模拟暂停时注水也暂停，按住左键并按 N 可单步注水。粒子数达到容量时自动停水。按 R 可恢复场景初态。

放置时，预览中心沿鼠标射线定位，可选水槽内或槽口上方的位置。每次确认都会添加一块，已有方块保留各自的材质和运动状态。可以把泡沫、松木和钢块放进同一水槽，观察沉浮、碰撞和堆叠。左键按住方块可拖动，轮廓重叠时会抓到鼠标下最靠近镜头的一块。拉边角会带动旋转，暂停时可按 N 单步。按 R 或切换实验场景会清空方块。

玻璃缸绕中心转动，最大可倾斜 75°，透明缸底可从下方观察水体。播放时，重力方向会随缸体姿态换算到缸内，水和物体会移向较低的一侧。暂停时也可调整角度。按 R 或切换场景会一并摆正玻璃缸。

橡胶鸭可重复放置、拖动，并随水流漂浮。鸭身、头、嘴和尾巴的组合碰撞体用于计算接触、浮力和鼠标拾取。按 R 或切换场景会一并清除。模型为 Plat251 制作的 CC0 资产，项目采用 threeD 打包的 GLB。 [Poly Haven 原资产](https://polyhaven.com/a/rubber_duck_toy) · [GLB 来源](https://threed.site/gallery/rubber-duck)

游泳圈会随水流漂浮，按住圈沿可拖动。可在同一个水槽内放置多个，按 R 或切换场景会清除。也可以用 `water interact ring` 打开放置预览。

从「交互 → 河豚」或输入 `water interact puffer` 可放置河豚玩具。河豚可拖动、随水流漂浮，并在复位时清除。模型使用 Quaternius 的 CC0 河豚模型，保留原网格和材质，固定在绑定姿势。 [模型原页](https://poly.pizza/m/UKHtgpxTOk)

从「交互」菜单可以放置海星、珊瑚和小帆船。海星和珊瑚会沉底，小帆船按松木密度计算浮力，默认浮在水面。三种物品都能拖动并随场景复位清除。模型保留原网格和材质，项目调整了放置尺寸、朝向、重心和碰撞体。三件模型均采用 [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/) 授权。

| 物品 | 控制台命令 | 模型来源 |
| --- | --- | --- |
| 海星 | `water interact starfish` | [Low Poly Starfish · gabrielmendesm](https://sketchfab.com/3d-models/low-poly-starfish-4a763a1c211044089b1315f9f025b027) |
| 珊瑚 | `water interact coral` | [Coral · \_dark_alice\_](https://sketchfab.com/3d-models/coral-2a3de20eda2748719133d0f5133af07c) |
| 小帆船 | `water interact sailboat` | [Felucca / Traditional Sailboat · wallstreetgoat](https://sketchfab.com/3d-models/felucca-traditional-sailboat-low-poly-749a3cc946874dbfa51d1c2c0b8eb0aa) |

分屏对比用同一帧模拟在左侧显示粒子、右侧显示着色后的水面。按 **V** 可切换整屏视图。粒子默认按流速着色。打开悬浮菜单中的「视觉」可查看固定色标或切换物理量。蓝色粒子较慢，黄色粒子较快。选择「垂直速度」可用蓝、白、红分辨下落、垂直速度为零和上升。选择「相对密度」可查看最近一次粒子邻域的密度估算，蓝色表示粒子较稀疏，白色接近静止参考密度，红色表示局部受压。暂停后可用 **N** 单步比较。同一菜单可以切回原始水色。

## 对比流体求解器

在「调试 → 流体求解器」选择 PBF、DFSPH 或 WCSPH。切换会恢复当前场景的水体初态、清空已加入的方块和水团，并保留播放或暂停状态。三种求解器都在 GPU 上运行，并共用粒子和水面视图。

| 求解器 | 控制台指令 | 压力处理 |
| --- | --- | --- |
| PBF（默认） | `water debug solver pbf` | 迭代修正粒子位置 |
| DFSPH | `water debug solver dfsph` | 迭代修正速度散度和预测密度 |
| WCSPH | `water debug solver wcsph` | 用状态方程计算压力，在固定步内使用多个声学子步 |

`water debug set iterations` 调整迭代预算，DFSPH 的两轮校正各用这份预算。`water debug set wc_sound_speed 24` 调整 WCSPH 的声速。较高声速会降低可压缩性，也会增加子步数。

APIC 暂缓接入。线性速度传输配合较低内聚力能让撞壁后的水幕破碎一些，15 秒静水对照仍有液面漂移。保留实验实现，求解器菜单与控制台入口均已禁用。

## 在游戏里调水感

悬浮菜单中「物理」的液体选项和 `water physics profile` 共用同一组预设，可以在模拟过程中切换。要比较同一初态，选好液体后进入「场景 → 开场落水」。

| 液体 | 控制台指令 | 适合观察 |
| --- | --- | --- |
| 清水（默认） | `water physics profile water` | 落水撞底、回流与飞溅 |
| 轻流水 | `water physics profile light_water` | 较弱的内聚和贴壁阻力，水流更容易散开 |
| 糖浆 | `water physics profile syrup` | 较慢的铺展，以及方块入液后的减速 |
| 蜂蜜 | `water physics profile honey` | 高黏性、强沿壁阻力下的整体流动 |

每份配置包含黏性、内聚、整体阻尼、玻璃吸附、沿壁阻力，以及方块受到的线性、二次和旋转阻力。数值按此水槽的尺度调校，用于对比流动手感。重力、方块材质、求解精度和水面外观可独立调节。输入 `water physics profile` 可查看当前配置和可选名称。微调液体参数后，菜单会显示与当前数值相符的预设或「自定义」。

在 Godot 编辑器中打开 [Profiles](Profiles) 内的 `.tres` 即可编辑预设。要新增液体，复制一份资源，用唯一英文文件名作为控制台名称，在 Inspector 的 Resource Name 中填写显示名，再拖入 Tank 根节点的 Liquid Profiles 数组。数组中第一份有效配置用于启动与 `water reset`。运行时微调只在当前游戏会话中生效。

| 想调整的效果 | 指令示例 |
| --- | --- |
| 减少水粒子之间的速度平滑 | `water physics set viscosity 0.006` |
| 让水滴更容易散开 | `water physics set cohesion 1.6` |
| 在同一暂停画面比较孤立飞滴的大小 | `water visual set spray_scale 1` 查看原尺寸，`water visual set spray_scale default` 恢复默认的 0.74 |
| 让水沿玻璃滑得更快 | `water physics set glass_drag 0.5` |
| 对照玻璃壁面摩擦 | `water physics set glass_friction 1.4` 启用试验，设为 `0` 恢复默认 |
| 查看物性参数、当前值、默认值和范围 | `water physics list` |
| 查询或恢复单个参数 | `water physics get viscosity`、`water physics set viscosity default` |
| 重播开场 | `water scene fall`，可用 `water debug pause` 和 `water debug step` 逐步查看 |
| 恢复全部默认参数 | `water reset` |

`viscosity` 是每步 XSPH 速度平滑系数。原有的 `water preset light` 和 `water preset original` 仍只切换五项流动与贴壁参数，便于单独保留方块阻力的实验值。通用 `water list`、`water get`、`water set` 和常用旧命令仍可使用。

参数在本次运行中有效，按 R 或切换实验场景会保留设置。`water debug set resolution 1`、`2`、`3` 分别从 9,600、32,400、76,800 个粒子开始，初始间距依次为 0.16、约 0.1067 和 0.08。切换粒子档位会重建 GPU 缓冲区并重播开场落水。默认使用第 3 档，粒子半径为 0.0365。 [LimboConsole v0.8.0](https://github.com/limbonaut/limbo_console/releases/tag/v0.8.0)

[求解器、水面重建与验证命令](README.txt)

海滩背景试稿存放在 `Environments`，素材均采用 CC0 授权。 [动画积云全景](https://3d.freegameui.net/en/skyboxes/anime-day-cumulus) · [Andreas Mischok 的蒙德洛海滩全景](https://polyhaven.com/a/spiaggia_di_mondello)

## 许可证

除第三方内容外，本项目采用 [MIT 许可证](LICENSE)。第三方插件、字体、模型、环境及水纹素材仍遵循各自的许可证和署名要求；素材来源见上文，随附许可文件保留在相应目录中。
