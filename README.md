# Jeek Music

简体中文 | [English](README.en.md)

简洁克制的 **Windows / Android 双端本地音乐播放器**：围绕你选择的音乐文件夹组织曲库，专注无损直出、避免不必要的 **SRC（采样率转换）** 与音效干扰，不做任何统计或追踪；内置本地 AI 智能标签、多设备点对点同步与 Windows MCP 接口。

**立即下载**：Windows 点击 **[下载 install.cmd](https://cnb.cool/tifish-dev/JeekMusic/-/releases/download/latest/install.cmd)** 运行即可自动测速安装（自动选择腾讯 CNB 或 GitHub 较快镜像）；Android 点击 **[下载 JeekMusic-android.apk](https://cnb.cool/tifish-dev/JeekMusic/-/releases/download/latest/JeekMusic-android.apk)**（更多方式见[下载与更新](#下载与更新)）。

## 核心特色

### 避免 SRC 重采样，不损音质、链路透明
- **Windows 共享模式自动匹配歌曲格式**：在不需要独占声卡、不影响其他软件发声的前提下，自动将 Windows 音频设备的采样率、有效位深与声道布局切换为与当前歌曲一致，避免系统混音器固定采样率触发 **SRC（采样率转换）**；暂停、停止或退出时自动恢复系统原配置。
- **Windows WASAPI 独占模式**：彻底绕过系统混音器，优先按歌曲原生采样率协商输出（绝不为凑高位深而偷偷升频，切歌遇到采样率变化直接重开设备，不为了无缝而做重采样）。
- **输出链路如实透明**：播放栏直接展示 `源文件采样率 → 实际设备采样率`、共享/独占模式及是否发生重采样，点击即可核对源文件与实际设备的采样率、有效位深/容器位深与声道，不拿软件内部浮点格式冒充设备真实位深。
- **零 DSP 干扰与全格式无损**：Windows 端基于自编译音频版 LGPL `libmpv`，支持无缝播放与 CUE 整轨逐样本衔接，覆盖 FLAC、WAV、AIFF、APE、WMA、TAK、WV、ALAC、Opus 等格式，软件音量恒定 100%（直接控制硬件端点主音量）；Android 端应用内不做重采样与任何音效处理，24-bit 音源以浮点 PCM 输出不截断，熄屏支持低功耗音频 Offload。

### 本地 AI 智能标签、演唱语言与个人口味学习
- **四维本地音频识别**：基于本地 YAMNet 模型自动识别 **运动 / 非运动**、**人声 / 纯音乐**、**古典 / 非古典**、**安静 / 非安静**，支持跨维度组合筛选（如“安静 + 纯音乐”或“运动 + 中文”），所有列表共享当前筛选条件。
- **本地演唱语言识别**：通过本地 Whisper tiny 多语种模型听音频识别 **中文 / 英文 / 混合语种**，不依赖歌名文字猜测；支持手工纠正并在已配对设备间同步结果。
- **越用越懂你的个人标签学习**：日常顺手修正四维标签即可反馈个人标准；Windows 端可按需在本地运行 CLAP 模型训练专属判断头并通过独立验证后自动生效，详见 [个人标签学习](docs/personal-tag-learning.md)。
- **全程离线、静默节制**：不上传任何音频、歌单或标注；PC 端低优先级运行且全屏时自动暂停，手机端默认仅充电时分析；**PC 分析完的结果可直接同步给手机复用**，避免手机重复耗电计算。

### 双端一体，免云账号的点对点同步
- **双端规则完全一致**：Windows 与 Android 共用曲库解析、艺术家拆分、中文拼音排序、CUE 分轨与智能标签规则，同一份音乐在两端保持一致的浏览体验。
- **原生多设备网状直连同步**：无需云账号或中继服务器，参考 Syncthing 采用对等网状连接、无需同步组；配对网络中任意一台设备即可自动获得全网所有设备的授权与连接能力，并可按设备自由开关同步，详见 [对等网状同步](docs/mesh-sync.md) 与 [设备音乐同步](docs/lan-sync.md)。
- **文件与个人数据一起走**：
  - 音乐文件双向增量同步，覆盖或删除前自动保留恢复备份；仅修改封面或歌词时自动复用原音频字节，无需重传整首无损音乐；支持仅 Wi-Fi 同步及兼容 Syncthing（`.stfolder` / `.stignore`）。
  - 播放列表、固定艺术家、智能标签分析结果与手工修正、歌词偏移自动合并。

### 专为中文与真实本地曲库打磨
- **以文件夹为中心**：支持多个本地目录、移动硬盘/U 盘（拔掉后保留歌单条目，插回自动恢复）与 Android SD 卡并列浏览；Windows 端双击或右键打开外部音频可直接临时播放而不污染曲库。
- **中文曲库专项优化**：自动修复 GBK 被误存为 Latin-1 的中文乱码标签；艺术家按拼音 A–Z 分组索引；支持**拼音首字母搜索**（如输入 `zjl` 搜周杰伦）与数字自然排序。
- **多艺术家拆分与文件名推断**：自动拆分 `A/B`、`A feat. B`、`A、B` 等合作写法（内置 `AC/DC` 等例外名单并可自定义）；缺标签时自动从文件名（`艺术家 - 标题`）推断；支持 CUE 整轨自动拆成单曲。
- **顺手的日常细节**：常听的艺术家可一键图钉固定到侧边栏/标签栏并跨设备同步；支持同目录 `.lrc`、内嵌歌词、双语歌词、按首调整偏移、迷你播放器与桌面歌词；可选在线批量补全封面和歌词（默认关闭），写入音频文件时严格保留原有非目标标签、不隐式升级 ID3 版本且保持原文件修改时间。

### 原生内置 MCP 接口（Windows）
- Windows 开发版与正式发布包统一内置标准 MCP Server（`JeekMusic.exe --mcp`），无需额外插件即可接入支持 MCP 的 AI 客户端。
- 直接复用客户端业务服务，支持自然语言搜歌、播放控制、队列与播放列表管理、智能标签与语言筛选/修正、音频输出切换及同步诊断，详见 [Windows MCP 使用文档](desktop/docs/mcp.md)。

### 克制、轻量、零追踪
- **明确不做**：无账号体系、无广告、无播放统计或行为追踪；不做均衡器、虚拟音效和花哨动态背景。
- **默认纯离线**：在线歌词与封面默认关闭；自动更新检查可随时关闭。
- **绿色免安装**：Windows 正式版使用 Avalonia + Native AOT 编译，解压即用，无需安装 .NET 运行时，支持绿色便携数据目录。

## 界面预览

Android 端：

<p>
<img src="mobile/fastlane/metadata/android/zh-CN/images/phoneScreenshots/1.png" width="200">
<img src="mobile/fastlane/metadata/android/zh-CN/images/phoneScreenshots/2.png" width="200">
<img src="mobile/fastlane/metadata/android/zh-CN/images/phoneScreenshots/3.png" width="200">
<img src="mobile/fastlane/metadata/android/zh-CN/images/phoneScreenshots/4.png" width="200">
</p>

## 下载与更新

- **Windows x64（一键自动安装，推荐）**：点击 **[下载 install.cmd](https://cnb.cool/tifish-dev/JeekMusic/-/releases/download/latest/install.cmd)**（腾讯 CNB 镜像），下载后双击运行即可自动测速选择较快镜像（腾讯 CNB 或 GitHub），自动下载、校验完整性、安装到 `%LOCALAPPDATA%\Programs\JeekMusic` 并创建快捷方式，无需安装 .NET；再次运行可保留 `data/` 数据原地更新。
- **Windows x64（手动解压绿色版）**：也可前往 [腾讯 CNB 最新版](https://cnb.cool/tifish-dev/JeekMusic/-/releases/tag/latest) 或 [GitHub 最新版](https://github.com/tifish/JeekMusic/releases/tag/latest) 下载 `JeekMusic-desktop-win-x64.zip`，解压到可写目录后运行 `JeekMusic.exe`。客户端默认每天检查更新，也可以在“设置 → 关于”手动检查。
- **Android**：前往 [腾讯 CNB 最新版](https://cnb.cool/tifish-dev/JeekMusic/-/releases/tag/latest) 或 [GitHub 最新版](https://github.com/tifish/JeekMusic/releases/tag/latest) 下载 `JeekMusic-android.apk`，也可以在应用内检查更新。

## 目录结构

| 目录 | 内容 | 状态 |
|---|---|---|
| [`desktop/`](desktop/) | 桌面端（Windows，Avalonia + .NET / Native AOT），包含[桌面端说明](desktop/README.md)与 [MCP 文档](desktop/docs/mcp.md) | 1.0 已发布，见 [Releases](https://github.com/tifish/JeekMusic/releases?q=desktop-v1.0) |
| [`mobile/`](mobile/) | 移动端（Android，Kotlin + Jetpack Compose）：独立的 Gradle 工程，包含[移动端说明](mobile/README.md)、文档（`mobile/docs/`）、开发脚本（`mobile/tools/`）和商店元数据（`mobile/fastlane/`） | 1.0 已发布，见 [Releases](https://github.com/tifish/JeekMusic/releases) |
| [`shared/`](shared/) | 双端共用的拼音数据、同步契约与跨平台测试用例 | 持续维护 |

Windows 和 Android 各自通过 GitHub Actions 构建、测试和发布。

Windows 开发版本可双击根目录 `build-and-run.cmd` 编译并启动 `bin/JeekMusic.exe`。目录布局与数据迁移见[桌面端开发说明](desktop/README.md#开发与验证)。

## 许可证

[MIT](LICENSE)
