# kugou-bt-lyrics

把酷狗音乐 PC 版正在播放的歌词，逐句显示到蓝牙音箱或车机的屏幕上（Windows）。

## 背景

不少带屏幕的蓝牙音箱和车机，会显示手机或电脑通过蓝牙 AVRCP 发来的歌曲标题。Windows 把系统媒体会话（SMTC）的标题转发给蓝牙设备，但酷狗 PC 版（20.x）不发布 SMTC 会话，所以音箱上看不到酷狗的任何信息。

本程序建立一个静音的 SMTC 会话，把酷狗当前这一句歌词写进标题。Windows 经 AVRCP 把它转发给音箱，音箱就会逐句显示歌词。

## 功能

- **歌词**：先读酷狗本地的 KRC 歌词缓存，取不到再从酷狗歌词接口下载，并缓存到本地。KRC 自带逐字时间轴，可选附带翻译。
- **进度同步**：以只读方式扫描酷狗进程内存，自动找出播放时钟。不用 OCR、不改动酷狗，换歌后自动跟上。
- **蓝牙联动**：指定音箱连上才开始工作，断开即关闭会话。
- **音箱按键**：音箱上的播放/暂停（以及音箱支持的切歌键）会转成媒体键交给酷狗。
- **后台运行**：登录后自动启动，无窗口；进程异常退出会自动重启。
- **蓝牙服务看门狗**（可选，需管理员安装）：Windows 中负责 AVRCP 的 AVCTP 服务（`BthAvctpSvc`）偶尔会卡死。这时电脑上看一切正常，音箱却收不到标题。看门狗在登录时和之后每 5 分钟检查一次，发现卡死就重启该服务。

## 环境要求

- Windows 10 / 11
- Windows PowerShell 5.1 和 .NET Framework 4.x（系统自带；程序用其中的 `csc.exe` 编译 WinRT 事件辅助库）
- 酷狗音乐 PC 版（在 20.0.90 上测试）
- 能显示 AVRCP 歌曲标题的蓝牙音箱或车机（在花再 Halo PixelBar 上测试）

## 安装

1. 下载本仓库到任意目录，例如 `D:\kugou-bt-lyrics`。
2. 复制 `config.example.json` 为 `config.json`，把 `BluetoothAddress` 改成你的音箱蓝牙地址。
   查地址：设备管理器 → 蓝牙 → 你的音箱 → 属性 → 详细信息 → 属性选「蓝牙设备地址」。
3. 用要显示歌词的那个 Windows 账户打开 PowerShell，在本目录运行：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\install.ps1
```

安装脚本会编译后台启动器 `KugouBtLyrics.exe`，注册登录时运行的计划任务 `KugouBtLyrics` 并立即启动。若提示拒绝访问，请以管理员身份运行同一账户的 PowerShell 再试。

以管理员身份运行时，还会注册看门狗任务 `KugouBtLyrics-AvctpWatchdog`：把 `AvctpWatchdog.ps1` 复制到 `C:\Program Files\KugouBtLyrics`，以 SYSTEM 身份运行。脚本放在只有管理员能改的目录，是为了防止普通用户借它提权。看门狗判定卡死的条件：

- 服务所在进程的线程数超过 100（正常约 20）；
- 或服务停在「正在停止 / 正在启动」超过 10 秒。

处理方式是先正常停止服务。停不下来时，如果该进程只承载这一个服务，就结束进程后重新启动服务。重启后 30 分钟内不会再次重启。

卸载（删除计划任务，以管理员运行时连同看门狗一起删除）：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\install.ps1 -Uninstall
```

前台调试运行（日志直接输出到窗口；先停掉计划任务，同一时间只允许一个实例）：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\KugouBtLyrics.ps1 -Console
```

## 配置

`config.json` 中的字段：

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| BluetoothAddress | string | 音箱蓝牙地址，如 `AA:BB:CC:DD:EE:FF`；留空表示不检查蓝牙，酷狗播放时始终工作 |
| RequireBluetooth | bool | 是否要求音箱已连接才工作，默认 `true` |
| LeadMs | int | 歌词提前显示的毫秒数，正数提前，默认 `0` |
| ShowTranslation | bool | 是否在歌词后附加翻译（`原文 / 翻译`），默认 `false` |
| PollMs | int | 工作时的刷新间隔，单位毫秒，默认 `150` |

修改配置后，重启计划任务生效：

```powershell
Stop-ScheduledTask -TaskName KugouBtLyrics; Start-ScheduledTask -TaskName KugouBtLyrics
```

## 运行文件

| 路径 | 说明 |
| --- | --- |
| `logs\bridge.log` | 运行日志，超过 2 MB 自动轮换 |
| `cache\` | 从接口下载的歌词缓存 |
| `KgBtWinRt.dll` | 首次运行时编译的 WinRT 事件辅助库 |
| `silence.wav` | 静音音频，用于维持媒体会话 |
| `C:\Program Files\KugouBtLyrics\avctp-watchdog.log` | 看门狗日志，只在发现卡死或出错时写入 |

## 工作原理

1. 枚举酷狗窗口，从主窗口标题解析当前歌手和歌名。
2. 在酷狗歌词目录（从 `%APPDATA%\KuGou8\KuGou.ini` 的 `DownloadPath` 读取）中查找对应 KRC 文件，解密并解析出逐行时间轴。
3. 对酷狗进程的可写内存做两次快照，找出随时间同步递增的数值，验证后选定为播放进度。扫描约需 5 秒。
4. 用 `Windows.Media.Playback.MediaPlayer` 循环播放静音音频，借它的 SMTC 会话按当前进度更新标题。

## 已知限制

- 音箱只能显示一行标题，所以每次只显示当前一句。
- 音箱按键靠模拟媒体键转给酷狗。锁屏时，或远程控制软件的窗口在前台时（按键会被转发到远端电脑），按键到不了本机酷狗。
- 进度定位依赖酷狗的内存布局。酷狗更新后如果定位失败，日志中会出现 `scan no match`。
- 只支持酷狗音乐 PC 版。
- 若日志显示会话已打开、歌词在更新，音箱却只显示自己的时钟等画面，多半是 AVCTP 服务卡死了：服务所在进程线程数异常多，重启时停在「正在停止」。没装看门狗时，可以管理员身份结束该服务的进程，再启动 `BthAvctpSvc`。开着「快速启动」时，关机不会重启系统服务，卡死会一直带到下次开机，只有「重启」才会清掉。

## 声明

- 程序只读取酷狗进程内存，不注入、不修改酷狗。
- 歌词版权归原权利人。程序只在本机显示歌词，不分发。
- 酷狗音乐、花再等名称属于各自的权利人，本项目与它们无关。

## 参考

- [LDDC](https://github.com/chenmozhijin/LDDC)：歌词下载工具，含酷狗 KRC 解析
- [kugou-lyrics-decoder](https://github.com/wxriw/kugou-lyrics-decoder)：KRC 解密
- [Lyricify Lite 支持的播放器](https://docs.lyricify.app/en/lyricify-lite/supported-apps/)

## 许可证

[MIT](LICENSE)
