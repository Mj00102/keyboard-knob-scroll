# 键盘旋钮控制翻页 · keyboard-knob-scroll

> 把白牌三模机械键盘上的「音量旋钮」改成**丝滑滚轮**，只影响这一把键盘，不动其他音量键，不装内核驱动。

![platform](https://img.shields.io/badge/platform-Windows%2010%2F11-blue)
![dotnet](https://img.shields.io/badge/.NET%20Framework-4.8-512BD4)
![driver](https://img.shields.io/badge/kernel%20driver-none-success)
![license](https://img.shields.io/badge/license-MIT-green)

---

## 目录

- [这是什么](#这是什么)
- [效果](#效果)
- [为什么改键软件改不了旋钮](#为什么改键软件改不了旋钮)
- [技术原理](#技术原理)
- [代码结构](#代码结构)
- [编译与运行](#编译与运行)
- [使用说明](#使用说明)
- [配置参考](#配置参考)
- [已知限制](#已知限制)
- [排错：怎么读日志](#排错怎么读日志)
- [适配你自己的键盘](#适配你自己的键盘)
- [参考与致谢](#参考与致谢)

---

## 这是什么

很多国产三模机械键盘（75 配列、带金属旋钮）的旋钮只有两种固件模式：

1. 调节**键盘背光亮度**
2. 调节**系统音量**

原始切换方式是 `Fn + 点按旋钮`。厂商驱动（如果有）通常也不开放「旋钮 → 滚动」这个映射。

本项目解决的问题：**让这个旋钮变成滚轮**，而且要求：

| 要求 | 状态 |
|---|---|
| 只影响这把键盘的旋钮，其他设备的音量键保持原样 | ✅ |
| 不装内核驱动、不改注册表、不改固件 | ✅ |
| 退出程序立刻恢复原状 | ✅ |
| 不是"转一格翻一页"，而是平滑滚动 | ✅ |
| 灵敏度可调（0.2 ~ 2.0 格/刻度） | ✅ |
| 旋钮转动时音量实际大小不变 | ✅ |
| **点按旋钮可在「翻页 / 音量」两种模式间切换** | ✅ |

**适用对象**：任何 Windows 上「旋钮通过 HID Consumer Control 上报音量」的键盘。

---

## 效果

```
         转旋钮
            │
            ▼
    ┌───────────────┐
    │  HID Col03    │  消费类报告（带设备路径）
    └───────┬───────┘
            │ ~2ms
            ▼
    ┌───────────────┐
    │ VK_VOLUME_UP  │  系统合成的键盘事件
    └───────┬───────┘
            │
      ┌─────┴─────┐
      ▼           ▼
   拦下        改发滚轮
   (不调音量)   (平滑滚动)
```

---

## 为什么改键软件改不了旋钮

这是本项目最关键的一节。很多人第一反应是装 PowerToys / AutoHotkey 改键，但会发现：

### 原因一：旋钮不在「键盘矩阵」里

一把键盘在系统里会拆成多个 **HID 顶层集合（Top-Level Collection）**：

```
设备管理器（本项目实测的 05AC:024F 键盘）
├── MI_00
│   ├── COL01  鼠标       (Usage Page 0x01, Usage 0x02)
│   ├── COL02  键盘       (Usage Page 0x01, Usage 0x06)
│   ├── COL03  用户控制   (Usage Page 0x0C, Usage 0x01)  ← 旋钮在这里
│   └── COL04  系统控制   (Usage Page 0x01, Usage 0x80)
├── MI_01      键盘
└── MI_02      厂商配置接口 (Usage Page 0xC0)
```

**所有改键软件改的都是 `0x01` 键盘页的按键矩阵**。旋钮走的是 `0x0C` 消费类控制页，在驱动眼里它跟"用户按了音量键"是一回事，不属于可映射的按键。

这解释了两件事：
- 为什么迈从（MCHOSE）这类有自研驱动的品牌能改旋钮——它在驱动里专门做了旋钮设置项
- 为什么白牌键盘（如"梦族 Z75"）改不了——固件写死，没有任何配置接口

### 原因二：全局改键会波及所有设备

`PowerToys` 的 Keyboard Manager、`SharpKeys` 的 Scancode Map，都是**全系统生效**的：

> Microsoft 官方文档：Scancode Map 的映射 "always apply to all keyboards connected to the system"。

所以一旦把 `Volume Up → Page Up` 全局映射，你笔记本自带的 `Fn + 音量键` 也会一起变成翻页。这不可接受。

### 原因三：低级钩子拿不到设备信息

```c
// KBDLLHOOKSTRUCT 里根本没有设备标识
typedef struct tagKBDLLHOOKSTRUCT {
    DWORD     vkCode;      // 虚拟键码
    DWORD     scanCode;    // 扫描码
    DWORD     flags;       // 标志位
    DWORD     time;
    ULONG_PTR dwExtraInfo;
} KBDLLHOOKSTRUCT;
```

`WH_KEYBOARD_LL` 能**拦截**，但无法判断"这个键是哪把键盘发的"。

---

## 技术原理

### 核心思路：钩子负责拦截，Raw Input 负责认设备

| 机制 | 能识别设备 | 能拦截 |
|---|---|---|
| `WH_KEYBOARD_LL` 低级钩子 | ❌ | ✅ |
| `Raw Input`（WM_INPUT） | ✅ | ❌ |

两者在**同一个线程**里运行，于是可以用「时间 + 键码」把两个流里的同一个事件配对，从而在钩子里知道设备来源。

参考实现：[keymapper.rs](https://github.com/mamrhein/keymapper.rs) 的 `docs/windows-architecture.md`，
它用的就是「低级钩子 + Raw Input 缓冲匹配」这套用户态方案，明确说明没有驱动组件。

### 但本项目遇到了一个额外情况

实测发现，这把键盘的旋钮信号链和 keymapper 描述的并不完全一样：

```
16:34:27.044  HID TARGET HID#VID_05AC&PID_024F&MI_00&Col03
16:34:27.045  HOOK vk=0xAF dn inj=True dt=1 knob=True
```

**关键观察**：

1. 旋钮先发 **HID 消费类原始报告**（`RIM_TYPEHID`），这个报告**带着设备路径**
2. 约 1~2ms 后，系统**合成**一个 `VK_VOLUME_UP/DOWN`，并且 `LLKHF_INJECTED` 标志位为 `true`
3. 如果只看键盘 Raw Input 那条流（`RIM_TYPEKEYBOARD`），它的 `hDevice` 解析出来是空的——**认不出设备**

所以直接照搬「键盘 Raw Input 匹配」会失败。本项目的做法是：

> **用 HID 消费类报告的时间戳做判定基准，不用键盘 Raw Input。**

### 判定流程

```
收到 RIM_TYPEHID 报告
   └─ 设备路径含目标 VID/PID ？
        └─ 是 → 记录 _lastKnobMs = 当前毫秒
                └─ 若距上次 > 350ms（新一轮转动）→ 记下当前系统音量
                └─ 重启 220ms 延时定时器

低级钩子收到 VK_VOLUME_UP / VK_VOLUME_DOWN
   └─ (now - _lastKnobMs) <= 200ms ？
        └─ 是 → 这是旋钮 → 拦截 + 发滚轮
        └─ 否 → 其他设备的音量键 → CallNextHookEx 放行
```

时间窗取值：`KNOB_WINDOW_MS = 200`。
实测 HID 报告与键盘事件间隔 1~2ms，200ms 有充足余量，同时远小于人手连续两次按键的间隔。

### 音量保护：为什么必须回滚

拦截了 `VK_VOLUME_UP` 并不等于"音量不会变"。

Windows 的消费类控制走的是另一条链路：`WM_APPCOMMAND` 直接投递给外壳（shell），
**没有任何用户态键盘钩子能拦截它**（这一点 keymapper.rs 的文档也明确写了）。

表现为：即使拦下键盘事件，音量条偶尔还是会动。

解决方案——**事后回滚**：

```csharp
// 旋钮动作开始时
Audio.TryGetVolume(out _volBefore);          // IAudioEndpointVolume::GetMasterVolumeLevelScalar
_volArmed = true;

// 动作结束（220ms 无新报告）后
Audio.TryGetVolume(out cur);
if (Math.Abs(cur - _volBefore) > 0.004f)
    Audio.TrySetVolume(_volBefore);          // 还原
```

用的是 Core Audio API（`IAudioEndpointVolume`），直接读写主音量标量，不是模拟按键。
这样即使 `WM_APPCOMMAND` 改了音量，也会被拉回原值——**净变化为零**。

### 平滑滚动引擎

目标是"丝滑"，所以不能一格 = 一页。

Windows 滚轮协议的单位是 `WHEEL_DELTA = 120`（一格）。但 `mouseData` 可以传**任意整数**，
现代程序（Chrome / Edge / 记事本 / VS Code / 资源管理器）会**累积小数增量**并平滑处理。

引擎设计：

```
一次旋钮刻度
   └─ add = round(灵敏度 × 120)        // 灵敏度 0.6 → 72 单位
   └─ _scrollUnits += add
   └─ 启动 15ms 定时器

每 15ms
   └─ chunk = min(剩余, 24)            // 每帧最多 0.2 格
   └─ SendInput(MOUSEEVENTF_WHEEL, chunk)
   └─ 剩余 -= chunk
```

效果：
- 灵敏度 0.2 → 24 单位，1 帧发完，极精细
- 灵敏度 2.0 → 240 单位，10 帧约 150ms 滑完，有惯性
- 快速连转 → 队列累积，最长可滑 10 格
- 反向转动 → 清空未发完的余量，避免"回头"

### 托盘与配置

`NotifyIcon` + `ContextMenuStrip`，所有设置写入 exe 同目录的 `settings.ini`，改完立即生效。

---

## 代码结构

单文件 `src/KnobRemap.cs`（约 740 行），按职责分区：

| 区域 | 类型 | 职责 |
|---|---|---|
| `Program` | static | 入口；支持 `--probe`（只观察不改写）与 `--selftest`（CoreAudio 自检） |
| `Settings` | class | `settings.ini` 读写、灵敏度范围钳制 |
| `MMDeviceEnumerator` / `IMMDevice` / `IAudioEndpointVolume` | COM 接口 | Core Audio 音量读写 |
| `Audio` | static | 音量读写的安全封装（失败不抛异常） |
| `SelfTest` | static | 命令行自检，验证 CoreAudio 可用 |
| `AppContext` | `ApplicationContext` | 托盘图标、菜单、设置持久化 |
| `AutoStart` | static | `HKCU\...\Run` 开机自启（可选，默认关） |
| `HiddenForm` | `Form` | 隐藏窗口：Raw Input 注册、键盘钩子、滚动动画、音量保护 |

### 关键 P/Invoke

```csharp
SetWindowsHookEx(WH_KEYBOARD_LL, ...)   // 拦截
RegisterRawInputDevices(RIDEV_INPUTSINK,
    UsagePage 0x01/Usage 0x06  键盘,
    UsagePage 0x0C/Usage 0x01  消费类)
GetRawInputData(...)                    // 取 hDevice
GetRawInputDeviceInfoW(RIDI_DEVICENAME) // 设备路径
SendInput(MOUSEEVENTF_WHEEL)            // 发滚轮
```

> `RIDEV_INPUTSINK` 很关键：它让窗口在**非前台**时也能收到 Raw Input，
> 否则你切到别的窗口旋钮就失效了。

---

## 编译与运行

### 依赖

- Windows 10 / 11
- .NET Framework 4.8（Windows 自带，无需安装）

### 一键编译

```bat
build.bat
```

或者手动：

```bat
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe ^
  /nologo /target:winexe /out:KnobRemap.exe ^
  /r:System.Windows.Forms.dll /r:System.Drawing.dll ^
  src\KnobRemap.cs
```

产物 `KnobRemap.exe` 约 **22 KB**，单文件，无外部依赖。

### 运行

```bat
KnobRemap.exe            :: 正常模式
KnobRemap.exe --probe    :: 探测模式：只记录日志，不改写任何输入
```

启动后右下角出现蓝色圆形托盘图标。

### 自检 CoreAudio

```bat
KnobRemap.exe --selftest
```

输出示例：

```
GetVolume -> True  value=0.4400002
SetVolume(0.5) -> True
after set: 0.5
Restore -> True
restored: 0.4400002  (orig=0.4400002)
```

---

## 使用说明

**点按旋钮**可以在「翻页」和「音量」两种模式间切换，会弹气泡提示。

右键托盘图标：

| 菜单项 | 说明 |
|---|---|
| **当前模式** | 显示「翻页 / 音量」，点击等价于点按旋钮切换 |
| **灵敏度** | 0.2 / 0.4 / 0.6 … 2.0，共 10 档，实时生效 |
| **平滑滚动** | 开＝逐帧动画；关＝一次性滚完 |
| **音量保护** | 开＝旋钮动作后还原音量；关＝保持系统行为 |
| **开机自动启动** | 写 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`（可选） |
| **打开日志** | 用记事本打开 `knob-remap.log`（仅探测模式会生成） |
| **退出** | 卸载钩子，立刻恢复原始行为 |

**静默运行**：正常模式下**不写日志、不弹任何气泡**。
当前状态通过托盘图标的悬停提示查看，例如 `KnobRemap · 翻页 · 0.6格`。

---

## 配置参考

`settings.ini`（与 exe 同目录，程序退出/修改时写入）：

```ini
StepPerTick=0.6      ; 每刻度滚动格数，0.2 ~ 2.0
Smooth=1             ; 1=平滑滚动，0=直接滚
VolumeGuard=1        ; 1=音量保护
AutoStart=0          ; 1=开机自启
ScrollMode=1         ; 1=翻页模式，0=音量模式（点按旋钮切换）
Match=VID_05AC&PID_024F   ; 目标设备匹配串
```

---

## 模式切换：点按旋钮

旋钮的**点按**原本发送 `VK_VOLUME_MUTE`（静音）。本程序把它征用为模式开关：

```
点按旋钮
   │
   ▼
HID Col03 报告（带设备路径）
   │  ≤200ms
   ▼
VK_VOLUME_MUTE
   │
   ├─ 判定为旋钮点击 → 吞掉静音事件
   ├─ 切换 scroll / volume 模式
   └─ 200ms 后检查静音状态，若被 WM_APPCOMMAND 改了 → 还原
```

两种模式的区别：

| 模式 | 转旋钮 | 点按 |
|---|---|---|
| **翻页**（默认） | 平滑滚动页面 | 切到音量模式 |
| **音量** | 正常调音量（放行，不拦截） | 切回翻页模式 |

要点：

- **点按不会真的静音**，只是切模式；静音状态由 `IAudioEndpointVolume::GetMute/SetMute` 保护
- 音量模式下属**完全放行**，键盘钩子不拦截，交回系统原生处理
- 模式会写入 `settings.ini`，重启后保持
- 托盘菜单第一项也显示当前模式，点击等价于点按旋钮

> 注意：请保持旋钮的**硬件模式**在"音量"档（即 `Fn + 点按` 切到的音量大档）。
> 如果切到了"键盘背光"档，旋钮发的是亮度键，本程序不会接管。

---

## 已知限制

诚实列出，避免你踩坑：

1. **音量 OSD 可能仍会闪一下**
   音量数值保证还原，但 Windows 外壳绘制的音量提示浮层由 `WM_APPCOMMAND` 触发，
   没有用户态接口可以阻止。要彻底消除只能上内核驱动（本项目明确不做）。

2. **少数老程序不响应小数滚轮增量**
   Windows 滚轮协议建议用 120 的整数倍。现代程序都能处理小数累积，
   但个别老程序只认 120。遇到"转了没动"，把灵敏度调到 1.0 以上。

3. **钩子超时保护**
   `WH_KEYBOARD_LL` 回调超过约 300ms 会被系统强制卸载。
   本项目在回调里只做常量时间判断，不做阻塞等待，因此安全。

4. **需要目标键盘在位**
   程序启动时不强制要求键盘已连接；连接后 Raw Input 会自动收到事件。
   但如果键盘换了 USB 口导致设备实例路径变化，`Match` 串仍按 VID/PID 匹配，通常不受影响。

5. **管理员窗口**
   当活动窗口是提权窗口时，普通权限进程的 `SendInput` 可能被系统拦截。
   本项目不请求提权（避免破坏"无感"要求）。

6. **仅 Windows**
   macOS 的对应方案是 Karabiner-Elements（它支持按设备过滤）；Linux 可用 keyd / evdev。

---

## 排错：怎么读日志

> 正常模式**不写日志**。排查问题请用探测模式启动：
> `KnobRemap.exe --probe`
> 日志写在 exe 同目录 `knob-remap.log`。

### 正常工作的日志长这样

```
16:34:27.044  HID TARGET HID#VID_05AC&PID_024F&MI_00&Col03
16:34:27.045  HOOK vk=0xAF dn inj=True dt=1 knob=True
16:34:27.052  HID TARGET HID#VID_05AC&PID_024F&MI_00&Col03
16:34:27.053  HOOK vk=0xAF up inj=True dt=1 knob=True
```

- `HID TARGET` = 收到目标键盘的消费类报告
- `dt=1` = 距 HID 报告 1 毫秒
- `knob=True` = 判定为旋钮，已拦截

### 常见异常

| 现象 | 原因 | 处理 |
|---|---|---|
| 有 `HID TARGET` 但**没有** `HOOK` 行 | 事件没进键盘钩子 | 检查钩子是否被安全软件拦截 |
| 有 `HOOK` 但 `knob=False` | `dt` 超过 200ms | 增大 `KNOB_WINDOW_MS` |
| 完全没有 `HID TARGET` | 设备路径不匹配 | 改 `settings.ini` 的 `Match` |
| `rawinput=False` 或 `hook=False` | 注册失败 | 以普通用户重启程序，检查安全软件 |

### 探测模式

`KnobRemap.exe --probe` 只记录、不改写，用来安全地摸清一把新键盘的信号：

1. 启动 probe 模式
2. 转动旋钮
3. 看日志里 `HID TARGET` 的设备路径与 `HOOK` 的 `vk` 码
4. 据此改 `Match`

---

## 适配你自己的键盘

### 第一步：找到设备

设备管理器 → 键盘 → 找到你的键盘 → 属性 → 详细信息 → 硬件 ID。

或者 PowerShell：

```powershell
Get-PnpDevice -Class HIDClass | Where-Object { $_.InstanceId -match "VID_" } |
    Select-Object FriendlyName, InstanceId
```

重点看 **Usage Page 0x0C（用户控制）** 的那个集合——旋钮就在那里。

### 第二步：确认信号链

1. `KnobRemap.exe --probe`
2. 转旋钮
3. 读日志

### 第三步：改匹配串

`settings.ini` 里把 `Match` 改成的你键盘 VID/PID，例如 `VID_1234&PID_5678`。

如果旋钮**不是**发音量键（比如发的是 `0x6F/0x70` 亮度键），需要同步改代码里的：

```csharp
private const byte VK_VOLUME_UP = 0xAF;
private const byte VK_VOLUME_DOWN = 0xAE;
```

改成对应的虚拟键码即可，其余逻辑不变。

---

## 参考与致谢

- [keymapper.rs · Windows architecture](https://github.com/mamrhein/keymapper.rs/blob/main/docs/windows-architecture.md)
  —— 系统阐述了「低级钩子 + Raw Input 设备识别」这套无驱动方案的边界与取舍，
  包括"消费类控制无法被键盘钩子拦截"这一关键结论。
- [AutoHotkey 论坛：能否区分两个键盘](https://www.autohotkey.com/boards/viewtopic.php?f=76&t=7545)
  —— 印证了低级钩子无法识别设备来源。
- Microsoft Docs：`LowLevelKeyboardProc`、`RAWINPUT`、`IAudioEndpointVolume`。

---

## License

MIT
