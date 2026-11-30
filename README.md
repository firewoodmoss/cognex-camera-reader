# CameraReader

CameraReader 是一款基于 C# 和 .NET 8 Windows Forms 开发的康耐视 In-Sight 相机采集工具，支持实时画面预览、软件触发、曝光调整、数字增益和设备固定 IP 设置，并通过虚拟 GigE 相机将图像接入本机 VisionMaster 4.4.0。

项目围绕工业视觉调试中的取图、参数调整和跨软件接入需求开发。它将相机连接、图像采集和网络配置集中在一个桌面界面中，适用于相机联调、现场画面检查，以及将康耐视图像送入 VisionMaster 进行后续处理。

## 主要功能

- **实时采集与预览** — 支持单次取图、连续软件触发和跟随外部采集，显示实际取图速率。
- **大画面显示** — 默认最大化，支持 F11、双击切换全屏和 Esc 返回，按原始比例显示图像。
- **采集参数调整** — 支持手动曝光写入和实拍参数读回，提供数字增益调整预览与输出亮度。
- **固定 IP 管理** — 支持读取网络配置、设定静态 IPv4、关闭 DHCP、保存并锁定地址，以及改址后验证同一台相机。
- **VisionMaster 接入** — 将采集图像通过虚拟 GigE 相机发布，支持本机 VisionMaster 4.4.0 连续采集和软件触发。

当前真机验证基于 Cognex In-Sight 2000-139C、固件 6.02.01 (029)，图像为 640 × 480 彩色画面。该环境下连续取图实测约 4.2～4.4 帧/秒，实际速度随相机作业、曝光和网络条件变化。其他型号与固件的兼容性需要进一步验证。

工程交付整理日期为 2026-11-30，以下包含运行方法、源码结构、编译命令与验证记录。

## 最终版与运行环境

软件入口为 `release/final/CameraReader.exe`，分发压缩包为 `release/CameraReader-final.zip`。解压后运行其中的 `CameraReader.exe`。请完整复制或解压软件目录，程序需要同目录的 DLL 和 JSON 文件。

运行需要 Windows 和 .NET 8 Desktop Runtime。源码使用 C#、.NET 8 Windows Forms，构建需要支持 .NET 8 的 SDK。本次采用 .NET SDK 9.0.315 发布，发布包依赖本机运行时。

## 连接相机

| 项目 | 默认值或已验证配置 |
| --- | --- |
| 相机型号 | Cognex In-Sight 2000-139C |
| 固件 | 6.02.01 (029) |
| 默认相机地址 | `192.168.0.40` |
| FTP 图像端口 | `21` |
| Native Mode 触发与参数端口 | `23` |
| Web HMI 曝光设置端口 | `8087` |
| 默认用户名 | `admin` |
| 默认密码 | 留空，已修改时填写实际密码 |
| 已验证原始画面 | `640 × 480` 彩色 BMP |

电脑和相机接入同一交换机或直接连接，设置可互通的 IP 网段。启动软件后会读取相机保存的最近一帧，需要实时采集时点击「开始实时拍摄」。

手动修改主界面「相机地址」后正常关闭窗口，软件会保存地址并在下次启动时自动填入。记录文件为 `%LOCALAPPDATA%\CameraReader\camera-ip.txt`。首次运行或文件无效时，软件使用默认地址。

## 画面与采集

- 软件默认最大化，预览按图像比例缩放。点击「全屏预览 (F11)」、按 F11 或双击画面可切换全屏，Esc 返回。
- 「读取当前画面」通过 FTP 下载当前无损 BMP，状态栏显示分辨率和耗时。FTP 不可用时可勾选「RB 兼容」后单次读取。
- 「开始实时拍摄」逐帧触发并下载图像。离线使用 `MT`，联机使用 `SW8`。联机触发要求当前作业允许 Native Mode 软件触发。
- 相机已连续采集或由外部设备触发时，勾选「跟随相机采集」，再点击「开始跟随刷新」。
- 状态栏显示更新数量、实际取图速率和最近画面的时间，图像内容相同时会显示未变化的状态。

连续采集启动时会读取曝光，离线触发后按曝光时间加上图像更新等待时间再下载。采集循环完成一帧后立即进入下一帧。读取曝光不可用时采用默认等待时间。

## 曝光、增益与灯管

输入曝光时间，单位为毫秒，再点击「应用手动曝光」。软件通过 Web HMI 更新当前作业的采集表达式，切换到手动曝光，再触发并读回实拍曝光。相机会按硬件步进取整。

修改曝光需要相机离线，并结束 In-Sight Explorer 等软件的编辑连接。曝光写入方式限定为已验证的 2000-139C、6.02.01 固件。需要长期保留曝光时，应通过相机作业保存流程保存当前作业。

「读取采集参数」显示实际曝光和硬件增益。此设备此前多个增益设定的实拍值始终为 0，界面提供「数字增益（倍）」调整亮度。数字增益范围为 `0.25～8.00`，`1.00` 为原始亮度，处理结果同时用于本地预览和发送给 VisionMaster 的画面。

「拍照并读取」会尝试联机以使用相机已有的灯管联动。离线锁阻止联机时，软件改用 `MT` 离线拍照，随联机开启的灯管可能处于关闭状态。临时联机拍照后先恢复离线再读图；相机原本已联机时，可勾选「拍照后离线」。灯管效果取决于现场接线和相机 I/O 配置。

## 设定设备固定 IP

1. 使用当前相机地址连接，停止实时采集和虚拟相机发布。
2. 点击地址旁的「设定相机 IP」，窗口会读回并预填地址、子网掩码和网关。
3. 填写新的 IPv4、子网掩码及可选网关，选择与电脑可互通的空闲地址。
4. 点击「应用固定 IP」。程序校验参数，按需解锁 IP，关闭 DHCP，写入静态参数，读回校验，启用 IP 锁并保存。
5. 当前地址需要更新时，相机会重启。程序最长等待约 45 秒，用新地址核对相机序列号、网络参数及 IP 锁，确认后更新主界面和本机地址记录。

修改前应保存需要保留的相机作业。保存或重连无法确认时，界面会提示新地址和失败阶段，处理后可按提示地址重新连接。

## VisionMaster 4.4.0 接入

1. 停止本地实时预览，填写本机虚拟网卡发布 IP，点击「发布虚拟相机」。此前已在 VMware VMnet8 的 `192.168.52.1` 上验证同机连接。
2. 在 VisionMaster「全局相机」中刷新，选择 `CameraReader / Cognex GigE Bridge`，序列号为 `CR2000139C`。
3. 按普通 GigE 相机连接并选择该图像源，支持连续采集和软件触发，已验证 RGB8 彩色画面。
4. 调整 CameraReader 的数字增益可同步调整发送图像的亮度。

使用时保持 CameraReader 运行并发布。更换电脑或网卡后，同机取图应选用没有海康 GigE 图像过滤驱动绑定的本机虚拟网卡，并填入该网卡实际地址。

可在工程根目录通过参数启动自动发布。

```powershell
.\release\final\CameraReader.exe --publish-virtual-camera
```

## 工程目录与源码

```text
康耐视相机画面读取/
├─ CameraReader/                 应用源码
├─ tests/                        模拟协议与回归验证
├─ release/
│  ├─ final/                     最终运行文件
│  └─ CameraReader-final.zip     最终软件压缩包
├─ .gitignore                    构建产物忽略规则
└─ README.md                     本工程说明
```

| 源文件 | 职责 |
| --- | --- |
| `CameraReader/Program.cs` | 启动 WinForms，解析自动发布参数 |
| `CameraReader/ReaderWindow.cs` | 主界面、全屏、采集调度、曝光和发布 |
| `CameraReader/CognexCamera.cs` | Native Mode 登录、触发、参数读取和 RB |
| `CameraReader/CognexCamera.Network.cs` | 网络校验、固定 IP、锁定、保存与重连 |
| `CameraReader/CameraIpDialog.cs` | 设备 IP 设置窗口 |
| `CameraReader/CameraAddressStore.cs` | 本机地址记录的读取和原子保存 |
| `CameraReader/CognexFtp.cs` | FTP BMP 下载、长度校验、取消和超时 |
| `CameraReader/CognexHmi.cs` | WebSocket HMI 曝光写入与采集表达式处理 |
| `CameraReader/LivePreview.cs` | 顺序采集、图像变化识别、失败重试 |
| `CameraReader/CameraFrame.cs` | BMP/RGB 转换及数字增益 |
| `CameraReader/GigEVisionCamera.cs` | 虚拟设备发现、控制与图像发送 |
| `CameraReader/GigEFeatures.cs` | 功能寄存器和 GenICam 描述 |
| `tests/Program.cs` | 本地模拟回归及可选真机检查入口 |

主界面使用异步操作和相机操作互斥，协调预览、曝光与虚拟相机取图。FTP 下载无损 BMP，虚拟相机转换为 RGB8 后发送。

## 编译与验证

在工程根目录执行发布命令。关闭调试符号生成，输出依赖 .NET 8 Desktop Runtime 的运行文件。

```powershell
dotnet publish CameraReader/CameraReader.csproj -c Release --artifacts-path ./obj/final-build -o release/final --self-contained false -p:DebugType=None -p:DebugSymbols=false
```

执行本地模拟测试，覆盖地址保存、静态 IP、数字增益、RB、FTP、触发与在线状态、曝光表达式和预览循环。

```powershell
dotnet run --project tests/CameraReader.Tests.csproj
```

以下命令需要现场相机在线，地址及默认账号须与现场一致。连续采集和新帧检查会触发相机拍照。

```powershell
dotnet run --project tests/CameraReader.Tests.csproj -- --network 192.168.0.40
dotnet run --project tests/CameraReader.Tests.csproj -- --acquisition 192.168.0.40
dotnet run --project tests/CameraReader.Tests.csproj -- --camera 192.168.0.40
dotnet run --project tests/CameraReader.Tests.csproj -- --capture-preview 192.168.0.40
dotnet run --project tests/CameraReader.Tests.csproj -- --verify-live-freshness 192.168.0.40
```

## 验证记录与适用范围

2026-11-30 整理交付时重新发布成功，全部本地模拟测试通过。

2026-11-11 的真机记录包括固定 IP 读回、原图下载、曝光写入、VisionMaster 4.4.0 同机接入，以及预览最大化、全屏与 Esc 恢复。连续采集 25 张实测约 `4.4 帧/秒`，正常界面运行约 `4.1～4.3 帧/秒`。另抽测 16 次，快速采集结果均与第二次读回的当前帧相同。

上述帧率属于当时硬件、网络、曝光和作业的测试结果，现场速度会随这些条件变化。本次整理完成了构建与本地模拟回归，现场硬件验证沿用历史记录。

## 协议参考

- [Cognex FTP 图像说明](https://docs.cognex.com/is_572/web/EN/ise/Content/Dialogs/SaveOpenDialogs.htm)
- [Cognex SW8 命令](https://docs.cognex.com/is_610/web/en/ise/content/Communications_Reference/SetEventAndWait.htm)
- [Cognex 联机控制](https://docs.cognex.com/is_610/web/en/ise/content/Communications_Reference/SetOnline.htm)
- [Cognex 网络设置](https://docs.cognex.com/is_630/web/en/ise/Content/Communications_Reference/SetNetwork.htm)
- [Cognex IP 地址锁](https://docs.cognex.com/is_640/web/en/ise/content/Communications_Reference/SetIPAddressLock.htm)
