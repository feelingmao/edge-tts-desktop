# Edge-TTS 朗读控制条

Windows 上的轻量朗读工具：用微软 Edge 的在线语音合成，配一条随时待命的桌面控制条。不装服务、不写注册表，整个目录拷走就能用。

## 它能做什么

- **复制文字按热键就读** —— `Ctrl + Alt + S` 直接朗读剪贴板内容
- **桌面控制条** —— 暂停/继续、停止、重听、点进度条跳转、拖音量，播完进度停在满格
- **长文不干等** —— 按句切段、4 路并发合成再拼接，比整篇一次性请求快 2~3 倍
- **剪贴板播放列表** —— 复制过的内容自动进列表，关掉再开还在，点一下重播
- **直接读文件** —— `txt` / `md` / `docx`，不用先转格式
- **命令行也能用** —— `tts 文字` / `tts 文件.txt` / `tts -Web 网址` / `tts -Out a.mp3`

## 播放列表

打开列表时会把剪贴板里的文字自动收进来（重复内容不会重复加），双击任意一条就重新合成朗读。列表存在本地 `playlist.json`，最多保留 300 条。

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

- `src/TtsBar.cs`、`src/PlaylistForm.cs` —— C# WinForms 控制条，编译成一个 exe，不依赖 PowerShell
- `python/player_service.py` —— 常驻播放服务，用 Windows 自带的 WMPlayer.OCX 解码播放，暴露 HTTP 接口
- `python/speak.py` —— 朗读入口：清洗文本 / 读文件 / 读剪贴板，交给合成，再通知服务播放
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
  /target:winexe /optimize+ /win32icon:app.ico `
  /out:TtsBar.exe `
  /r:System.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll `
  src\TtsBar.cs src\PlaylistForm.cs
```

不依赖 Visual Studio，也不依赖 .NET SDK。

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

## 分段合成的参数

`synth.py` 的关键参数：

- `--max-len`：每段字数，默认 600（控制条里用的是 200）
- `--concurrency`：并发路数，默认 4，建议不超过 6，再高容易被服务端限流

实测（同一台机器、同一网络）：

| 字数 | 整段一次性 | 分 5 段并发 |
|---|---|---|
| 401 | 约 25 秒 | 8.5 秒 |
| 874 | 约 30 秒 | 12.9 秒 |

拼接时会把每段自带的 ID3v2 / ID3v1 标签剥掉再合并，播放器看到的是一个连续音频，时长和拖拽都正常。

## 目录结构

```
.
├─ src/                 控制条 C# 源码
├─ python/              合成、播放、命令行脚本
├─ docs/使用说明.md      详细用法（音色表、参数表、常见问题）
├─ images/              截图
└─ build.ps1            编译脚本
```

## 已知限制

- 依赖微软在线语音接口，断网不可用；不需要账号，但需要能连上 `speech.platform.bing.com`
- 合成要等全部段落回来才开播，每千字约 8~12 秒
- 合成阶段不能中断，合成完才开始播放
- 控制条的置顶在某些全屏应用下会被压住

## 致谢

语音合成用的是 [rany2/edge-tts](https://github.com/rany2/edge-tts)，本项目只是给它套了个 Windows 上更好操作的壳。
