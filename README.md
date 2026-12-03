# PROChineseOverlay — Pokemon Revolution Online (PRO) 实时悬浮汉化助手

面向 **Pokemon Revolution Online (PRO)** 的外置桌面实时悬浮汉化助手（Windows 10/11）。  
采用 **纯外部无侵入截屏 + 本地离线 OCR（RapidOCR PP-OCRv4 / Windows OCR 双引擎）+ 鼠标穿透原位贴字** 架构，**不修改游戏文件、不注入游戏进程、不受游戏更新影响**。

## 核心特性

- **原位贴字 + 鼠标穿透**：自动附着 `PROClient` 窗口，精准将中文覆盖在对应英文位置上，鼠标点击完全穿透到游戏内，不影响操作。
- **双离线 OCR 引擎随时切换**：
  - **RapidOCR (PP-OCRv4)**（默认）：不依赖 Windows 语言包，针对 800×600 等小分辨率下的 8~10px 带描边像素字体识别率极高。
  - **Windows OCR (WinRT)**：超低延迟备用引擎（安装 Windows 英语语言包后效果最佳）。
- **内置 1,197 条宝可梦专用词典**（`Dictionaries/`）：
  - `menus.json`：登录、主菜单、设置、背包、战斗选项、18 属性、25 性格、异常状态等
  - `pokemon.json`：关都/城都全图鉴 + 3~8 世代热门精灵官方中文名
  - `moves.json`：常见与对战高频技能
  - `items.json`：精灵球、药品、树果、进化石、携带道具与 PRO 特色道具
  - `patterns.json`：野生遭遇、技能释放、升级、收服、道路名等动态句式
- **智能优化与热重载**：
  - `PrintWindow` 直接抓取游戏窗口帧，天然避开顶层中文浮层、无闪烁；
  - 帧哈希变化检测，画面静止时跳过推理，降低 CPU 占用；
  - 去空格精确匹配 + 编辑距离模糊容错，显著提升 OCR 命中率；
  - 自动采集未翻译英文到 `Dictionaries/untranslated.txt`，修改词典后按 `F9` 即可热重载。

## 快捷键

| 快捷键 | 功能 |
| :--- | :--- |
| `F8` | 暂停 / 恢复中文悬浮层 |
| `F9` | 热重载 `Dictionaries/` 下的所有词典 |
| `F10` | 强制刷新当前画面识别 |

## 环境要求与构建运行

1. **安装依赖**：
   - Windows 10 / 11 (x64)
   - [.NET 10 SDK](https://dotnet.microsoft.com/download)（或 .NET 10 Windows Desktop Runtime）
   - Python 3.10+ 及 RapidOCR 引擎（如仅使用 Windows OCR 可跳过）：
     ```bash
     pip install rapidocr-onnxruntime
     ```

2. **编译与运行**：
   ```bash
   git clone https://github.com/chenyukai1/pro.git
   cd pro
   dotnet build PROChineseOverlay.csproj -c Release
   ```
   运行生成的 `bin/Release/net10.0-windows10.0.19041.0/PROChineseOverlay.exe`，再打开 `PROClient.exe` 即可。

## 扩充词典

- 点击控制条上的 **「📂 词典目录」** 即可打开 `Dictionaries/` 文件夹。
- 可直接编辑 `menus.json` / `pokemon.json` / `moves.json` / `items.json`，或新建 `custom.json`（最高优先级）。
- 保存后在游戏里按 **`F9`** 立即生效，无需重启软件。

## 目录结构

```text
├── Core/
│   ├── NativeMethods.cs       # Win32 窗口定位、PrintWindow 截屏、鼠标穿透与全局热键
│   ├── RapidOcrClient.cs      # 常驻后台 RapidOCR (PP-OCRv4) 管道客户端
│   ├── ScreenOcrService.cs    # 双引擎离线 OCR 调度与帧变化跳过
│   └── TranslationEngine.cs   # 多级词典、去空格索引、正则句式与模糊容错翻译引擎
├── OcrWorker/
│   └── rapidocr_worker.py     # 本地常驻 RapidOCR (PP-OCRv4) 推理脚本
├── Dictionaries/              # 菜单、精灵、技能、道具与动态句式 JSON 词典
├── OverlayWindow.xaml(.cs)    # 鼠标穿透原位贴字透明浮层
└── ControlWindow.xaml(.cs)    # 悬浮控制条与参数调节
```
