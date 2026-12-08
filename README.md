# Edge-TTS 朗读控制条

Windows 上的轻量朗读工具：用微软 Edge 的在线语音合成，配一条随时待命的桌面控制条。不装服务、不写注册表，整个目录拷走就能用。

## 它能做什么

- **复制文字按热键就读** —— `Ctrl + Alt + S` 直接朗读剪贴板内容
- **一个窗口搞定全部** —— 控制条和播放列表合在一起，点「列表」就地展开，上方空间不够就自动往下翻
- **长文不干等** —— 200 字一段、24 路并发合成再拼接，1 万字约 30 秒；期间实时显示「合成中 42/66」
- **听过的不用再等** —— 同一段内容第二次点，0.3 秒直接开播（按内容 + 音色 + 语速做缓存）
- **直接读文件** —— `txt` / `md` / `docx` / `csv` / `srt`，读过的文件也进列表，显示文件名
- **大小随你调** —— 右下角拖手柄或 `Ctrl + 滚轮` 整体缩放 0.8×~1.5×，圆角窗、不挡屏幕
- **命令行也能用** —— `tts 文字` / `tts 文件.txt` / `tts -Web 网址` / `tts -Out a.mp3`

## 控制条

一条 640×126 的窄条，贴着屏幕边缘放着就行。它不常驻置顶：点中它时浮到最前，焦点一转到别的程序就自动退到后面，不会一直压着网页和播放器：

- 第一行：播放/暂停、停止、重听、列表、文件、当前标题、最小化、关闭到托盘
- 第二行：进度条 + 已播/总时长 + 音量
- 第三行：状态（含合成进度）、音色、语速

点「列表」在同一个窗口里展开播放列表，再点一次收起。展开方向自动判断：控制条靠上就往下展开，靠下就往上展开。

## 播放列表

打开列表时会把剪贴板里的文字自动收进来（重复内容不会重复加），双击任意一条就朗读。文件类条目显示文件名，双击重播；文件改过内容会自动重新合成。列表存在本地 `playlist.json`，最多保留 300 条，关掉再开还在。

## 它是怎么组成的

三个部分，彼此用本地 HTTP 串起来，任何一块挂掉都不影响其它部分启动：

```
┌──────────────┐  HTTP 127.0.0.1:8765  ┌─────────────────┐
│  TtsBar.exe  │ ────────────────────► │ player_service  │
│  控制条窗口   │   播放/暂停/跳转/音量   │ WMPlayer.OCX    │
└──────┬───────┘                       └─────────────────┘
       │ 拉起                                ▲
       ▼                                     │ 播放 mp3
┌──────────────┐   分段并发合成 + 拼接         │
│  speak.py    │ ──────────────────────────────┘
│  synth.py    │ ──► 微软语音接口
└──────────────┘
```

- `src/TtsBar.cs`、`src/TtsBar.Playlist.cs` —— C# WinForms 控制条（单窗口，列表内嵌；主窗口用 `partial class` 分两块：界面/布局/拖动缩放 与 播放列表/状态轮询），编译成一个 exe，不依赖 PowerShell
- `src/UiKit.cs` —— 自绘控件集合（按钮、下拉、进度条、滑块），全部代码绘制，无第三方依赖
- `python/player_service.py` —— 常驻播放服务，用 Windows 自带的 WMPlayer.OCX 解码播放，暴露 HTTP 接口
- `python/speak.py` —— 朗读入口：清洗文本 / 读文件 / 读剪贴板，查缓存、交给合成，再通知服务播放
- `python/synth.py` —— 分段并发合成，去掉每段 ID3 头后按字节拼接
- `python/tts.ps1`、`tts.cmd` —— 命令行入口

## 安装

需要 Windows 10/11 和 .NET Framework 4.x（系统自带）。

1. 下载便携版 Python 3.13，解压到项目根目录的 `python\` 下（确保 `python\python.exe` 存在）

2. 安装依赖：

```powershell
.\python\python.exe -m pip install edge-tts pywin32 mutagen -i https://pypi.tuna.tsinghua.edu.cn/simple
```

3. 编译控制条：

```powershell
.\build.ps1
```

4. 把 `python\` 加进 PATH，之后命令行直接 `tts 你好`。控制条双击 `TtsBar.exe` 即可。

## 编译

`build.ps1` 调用系统自带的 csc：

```powershell
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" `
  /target:winexe /optimize+ /codepage:65001 /win32icon:app.ico `
  /out:TtsBar.exe `
  /r:System.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll `
  src\TtsBar.cs src\TtsBar.Playlist.cs src\UiKit.cs
```

不依赖 Visual Studio，也不依赖 .NET SDK。`/codepage:65001` 让 csc 按 UTF-8 读源码，所以源码文件存成无 BOM 也能正确编译中文注释和字符串字面量。

## 播放服务的接口

`player_service.py` 在 `127.0.0.1:8765` 上提供：

| 方法 | 路径 | 说明 |
|---|---|---|
| GET | `/status` | 返回 `{state, title, pos, dur, volume}` |
| POST | `/play` | `{"file": "...", "title": "..."}` |
| POST | `/pause` `/resume` `/toggle` `/stop` | 播放控制 |
| POST | `/seek` | `{"pos": 12.5}` |
| POST | `/volume` | `{"value": 60}` |
| POST | `/rate` | `{"value": 1.2}` |

`state` 取值 `playing` / `paused` / `stopped` / `ended`。服务是单实例的，端口被占用就直接退出。

## 合成速度与缓存

`synth.py` 的关键参数：

- `--max-len`：每段字数，默认 600（控制条里用的是 200）
- `--concurrency`：并发路数，默认 8，控制条用 24

同一台机器、同一网络下的实测（11,196 字，切成 66 段）：

| 并发 | 耗时 |
|---|---|
| 4（旧默认） | 115 秒，且并发互删临时文件导致偶发失败 |
| 8 | 61 秒 |
| 16 | 39 秒 |
| **24（现默认）** | **31 秒** |
| 32 | 36 秒（抖动变大，反而慢） |

拼接时会把每段自带的 ID3v2 / ID3v1 标签剥掉再合并，播放器看到的是一个连续音频，时长和拖拽都正常。

**缓存**：`speak.py --cache <指纹>` 时，合成结果落到 `cache\<指纹>_<音色>_<语速>.mp3`。同一段内容 + 同音色语速再点一次，直接播放，0.3 秒开播。文件条目用「路径 + 大小 + 修改时间」做指纹，改过文件会自动重新合成。缓存保留 7 天。

## 目录结构

```
.
├─ src/                 控制条 C# 源码
├─ python/              合成、播放、命令行脚本
├─ docs/使用说明.md      详细用法（音色表、参数表、常见问题）
└─ build.ps1            编译脚本
```

## 已知限制

- 依赖微软在线语音接口，断网不可用；不需要账号，但需要能连上 `speech.platform.bing.com`
- 首次合成要等全部段落回来才开播，每千字约 3 秒（24 路并发）
- 合成阶段不能中断，合成完才开始播放
- 控制条不常驻置顶，失焦后会退到其它窗口后面，要点任务栏或托盘图标才能重新调回最前

## 致谢

语音合成用的是 [rany2/edge-tts](https://github.com/rany2/edge-tts)，本项目只是给它套了个 Windows 上更好操作的壳。
