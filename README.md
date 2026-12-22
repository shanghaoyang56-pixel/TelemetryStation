# TelemetryStation 遥测地面站上位机

[![CI](https://github.com/shanghaoyang56-pixel/TelemetryStation/actions/workflows/ci.yml/badge.svg)](https://github.com/shanghaoyang56-pixel/TelemetryStation/actions/workflows/ci.yml)

C# / WPF 遥测数据采集与监控上位机。支持串口、TCP（自定义二进制协议）和 Modbus TCP 三种接入方式，实现实时监控、遥控、固件升级、原始数据录制回放、告警和历史查询。

仓库自带模拟下位机，可注入丢帧、误码和拆包，不需要硬件就能完整运行。**目前只对接过模拟器，串口通道没有接过真实设备。**

![实时监控](docs/images/realtime.png)

## 功能

- **协议解析**：`EB 90` 帧头 + 长度 + CRC-16 的二进制协议，用状态机处理粘包、半包、假帧头和半包超时
- **三种接入方式**：串口、TCP、Modbus TCP，界面一键切换；断线（包括 USB 转串口被拔掉）后按指数退避自动重连
- **可配置的遥测参数表**：用 JSON 描述参数的位置、类型、字节序和换算，增改参数不用改代码；超出正常范围标红
- **遥控指令**：按序号匹配应答，1 秒超时重发，最多 3 次
- **固件升级**：分块发送、逐块确认，断线或取消后从断点继续，最后做整包 CRC-32 校验
- **录制与回放**：录下解帧之前的原始字节，可按 0.5–50 倍速回放，重新走一遍解析、统计和告警，用于复现现场问题
- **链路监视**：双向心跳，3 秒没有确认链路正常就报警；TCP 下主动断开重连，能发现对端掉电造成的半开连接
- **告警**：温度、电压、电流、姿态四条规则，连续 N 点越限才触发，恢复需超过回差
- **存储**：SQLite 后台批量写入，历史曲线、CSV 导出，自动清理过期数据

| 遥测参数表 | 固件升级 |
| --- | --- |
| ![参数](docs/images/parameters.png) | ![升级](docs/images/firmware.png) |
| **回放录制的数据** | **历史查询** |
| ![回放](docs/images/replay.png) | ![历史](docs/images/history.png) |

## 快速开始

需要 Windows 10/11 和 [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)。

```powershell
git clone https://github.com/shanghaoyang56-pixel/TelemetryStation.git
cd TelemetryStation

# 终端 1：模拟下位机，1% 丢帧
dotnet run --project src/TelemetryStation.Simulator -- --tcp 9000 --drop 0.01

# 终端 2：上位机，选 TCP，点“连接”
dotnet run --project src/TelemetryStation.App
```

其他玩法：

| 想试什么 | 怎么做 |
| --- | --- |
| 扩展参数 | 模拟器加 `--extended`；上位机“设置”里选 `docs/telemetry-extended.json`，重新连接 |
| 误码和拆包 | 模拟器加 `--corrupt 0.05 --split`，看通信统计 |
| Modbus TCP | 模拟器改用 `--modbus 5020`，上位机选 Modbus |
| 串口 | 用 com0com 建一对虚拟串口，模拟器 `--port COM4`，上位机选 COM3 |
| 固件升级 | “固件升级”页任选一个小于 4 MB 的文件；升级途中关掉模拟器再打开，观察重试（模拟器重启后接收区会清空，所以从头传） |
| 回放 | 点“录制原始数据”，停止后把连接方式切到“回放” |

## 架构

```
     ┌────────────── TelemetryStation.App (WPF, MVVM) ──────────────┐
     │  每 50 ms 从队列批量取数据，刷新曲线、参数表和状态灯                │
     └───────────────────────────┬──────────────────────────────────┘
                                 │ ITelemetrySource
     ┌──────────── TelemetryStation.Infrastructure ─────────────────┐
     │  FrameTelemetrySource                    ModbusTelemetrySource│
     │   ├─ AcquisitionService  解帧、解码、分发       轮询保持寄存器      │
     │   ├─ CommandService      应答匹配、超时重发                       │
     │   ├─ FirmwareUpdateService                                    │
     │   └─ LinkMonitor         链路存活判定                            │
     │  ITransport：TcpTransport / SerialTransport / ReplayTransport │
     │  TelemetryRecorder → SQLite        AlarmService               │
     └───────────────────────────┬──────────────────────────────────┘
     ┌──────────── TelemetryStation.Protocol ───────────────────────┐
     │  帧、CRC、负载编解码、参数表，不涉及 IO                             │
     └──────────────────────────────────────────────────────────────┘
```

协议、参数表和录制文件格式见 [docs/protocol.md](docs/protocol.md)。数据库、设置、日志和录制文件在 `%LocalAppData%\TelemetryStation\`。

## 几个设计点

- **接收线程只入队**：曲线、写库都不在接收线程上做，界面卡顿不影响收数据。
- **回放是一种传输方式**：`ReplayTransport` 和 TCP、串口实现同一个接口，所以解析、统计、告警的代码完全不用区分数据来自现场还是文件。回放数据不写入历史库。
- **升级进度以下位机为准**：每次应答都带“下一个期望的偏移”，丢应答、重复块、断线、下位机重启都靠它对齐，上位机不自己猜。
- **每条新连接重新计时**：对端连得上但不说话时会反复重连并告警，而不是只处理“说过话之后又沉默”的情况。
- **参数表出错就报错**：字段拼错、偏移越界时拒绝加载并说明原因，不会悄悄用错误的换算显示数值。

## 测试

```powershell
dotnet test
```

共 117 个测试。通信层的测试让上位机通过真实的 TCP 连接对接模拟下位机，覆盖指令重发、丢帧误码统计、断线重连、固件续传，以及录制后回放得到完全相同的数据。CI 还会在 Windows 上打开界面，自动走一遍连接、指令、告警、升级和回放，并保存截图。

## 已知限制

- 串口通道没有用真实硬件验证
- 扩展参数只实时显示，不写入历史库
- 固件升级是停等方式，速度受往返时延限制

## 技术栈

C# 12 / .NET 8、WPF、CommunityToolkit.Mvvm、ScottPlot、NModbus、SQLite + Dapper、Serilog、xUnit

## 许可证

MIT
