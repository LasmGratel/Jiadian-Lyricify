# Jiadian Lyricify

将 **Lyricify Fusion (`Lyricify Lite`)** 的原生「歌词舞台」(`PageLyricifyLyricsStage`) 在主机侧高性能渲染，并通过 WinUSB 实时增量推送到 **佳点 V2** 小屏（`320×240`）。

## 使用方法

安装 [Lyricify Fusion](https://github.com/WXRIW/Lyricify-App/releases/tag/fusion-v1.3.5)，然后双击启动 JiadianLyricify.exe。

## 常用命令

```powershell
# 1. 启动 Lyricify Lite 并注入歌词舞台推流（无参数默认 run --restart）
.\JiadianLyricify.exe
# 或携带参数：
.\JiadianLyricify.exe --lyrics-scale 1.45 --fps 30
# 可选参数：
#   --no-restart                  不重启已运行的 Lyricify Lite
#   --virtual-size 640x480        虚拟舞台画布（放大数值可让文字相对更小，缩小则更大）
#   --fps 30                      目标帧率上限 (1..60)
#   --brightness 128              启动时设置亮度 (0..255)
#   --rotation 2                  启动时设置旋转 (0..3)
#   --no-dither                   关闭 4×4 Bayer 有序抖动
#   --show-logo                   显示左上角 Lyricify Logo（默认隐藏）
#   --hide-playback-info          隐藏左下角专辑封面与歌名/歌手信息（默认常显）
#   --lyrics-scale 1.45           歌词舞台字体缩放倍率 (0.5..3.0，默认 1.45)
#   --playback-info-scale 1.0     左下角专辑信息缩放倍率 (0.5..2.0，默认 1.0)
#   --host-mode cloaked|offscreen|layered   宿主窗口隐藏模式（默认 cloaked）
#   --capture-mode gpu|wpf        抓帧模式（默认 gpu）
#   --detach                      启动后立即返回，不占用终端

# 2. 运行中实时控制
.\JiadianLyricify.exe status
.\JiadianLyricify.exe snapshot .\stage.png
.\JiadianLyricify.exe brightness 160
.\JiadianLyricify.exe rotation 2
.\JiadianLyricify.exe follow-off 1
.\JiadianLyricify.exe pause
.\JiadianLyricify.exe resume
.\JiadianLyricify.exe stop   # 退出 LIVE 模式并释放 USB，Lyricify Lite 保持运行
.\JiadianLyricify.exe start  # 重新开始推流

# 3. 探测 USB 设备信息（型号、分辨率、电压、亮度、旋转、跟随息屏）
.\JiadianLyricify.exe probe-usb

# 4. 硬件帧率与 ACK 诊断
.\JiadianLyricify.exe diag-usb
.\JiadianLyricify.exe test-pattern --mode dirty --seconds 3
.\JiadianLyricify.exe test-pattern --mode full --seconds 2
```

## 构建单文件

```powershell
dotnet build G:\jiadian-lyricify\JiadianLyricify.slnx -c Release
dotnet run --no-build --project G:\jiadian-lyricify\tests\JiadianLyricify.Tests\JiadianLyricify.Tests.csproj -c Release

# 发布单文件 JiadianLyricify.exe（内置 JiadianLyricify.Hook.dll，无多余 DLL）
dotnet publish G:\jiadian-lyricify\src\JiadianLyricify.Launcher\JiadianLyricify.Launcher.csproj `
  -c Release -r win-x64 -p:PublishSingleFile=true --self-contained false `
  -p:DebugType=none -p:DebugSymbols=false -o G:\jiadian-lyricify\dist
```

## `config.json` 说明

| 字段 | 默认值 | 说明 |
| --- | --- | --- |
| `lyricifyExePath` | `C:\Users\nanam\AppData\Local\Lyricify Lite\Lyricify Lite.exe` | Lyricify 可执行文件路径 |
| `width` / `height` | `320` / `240` | 物理小屏分辨率（自动按 DPI 缩放修正到精确物理像素） |
| `virtualWidth` / `virtualHeight` | `640` / `480` | 虚拟舞台渲染尺寸（经 `Viewbox` 等比缩放到 `320×240`） |
| `targetFps` | `30` | 目标帧率（1..60） |
| `deviceSerial` | `null` | 指定设备序列号，`null` 自动选择首台 |
| `brightness` / `rotation` / `followOff` | `null` | 连接 USB 时自动下发的可选显示参数 |
| `enableDithering` | `true` | 开启确定性 4×4 Bayer 抖动以消除 RGB565 色带 |
| `hideCloseButton` | `true` | 持续隐藏右上角关闭按钮 |
| `hidePlaybackControls` | `true` | 持续隐藏底部播放控制栏 |
| `hideFpsOverlay` | `true` | 持续隐藏 FPS 浮层 |
| `hideLogo` | `true` | 持续隐藏左上角 Lyricify Logo |
| `showPlaybackInfo` | `true` | 持续显示左下角专辑封面、歌名与歌手信息（自动取消闲置淡出并放宽宽度避免截断） |
| `lyricsScale` | `1.45` | 歌词舞台 `LayoutTransform` 缩放倍率（0.5..3.0，自动换行不裁切） |
| `playbackInfoScale` | `1.0` | 左下角专辑信息栏缩放倍率（0.5..2.0） |
| `hostWindowMode` | `"cloaked"` | 宿主窗口隐藏模式：`"cloaked"`（推荐）/ `"layered"` / `"offscreen"` |
| `captureMode` | `"gpu"` | 抓帧模式：`"gpu"`（`PrintWindow` 推荐）/ `"wpf"`（`RenderTargetBitmap`） |

## 日志与排查

- Hook 运行日志位于 `%LOCALAPPDATA%\jiadian-lyricify\hook.log`。
- 若 `cloaked` 模式在特定显卡/系统上出现黑屏或画面静止，可切换 `--host-mode layered` 或 `--host-mode offscreen`。
- 播放器暂停或无活跃 Windows SMTC 会话时，舞台可能停留在封面背景或待机界面；开始播放音乐后即会显示实时歌词。
