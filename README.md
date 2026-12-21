# TelemetryStation 遥测地面站上位机

基于 C# / .NET 8 / WPF 的遥测数据采集与监控上位机。支持串口、TCP（自定义二进制协议）和 Modbus TCP 三种接入方式，界面一键切换；解析后实时显示、统计通信质量，并下发遥控指令。仓库内附模拟下位机，可注入丢帧、误码和拆包，用来验证解析与统计是否可靠。

> 截图 / GIF：待补充

**下载**：在 [Releases](../../releases) 下载 `TelemetryStation-win-x64.zip`，解压即用，不需要安装 .NET。

## 功能

- 自定义二进制协议：`EB 90` 帧头 + 长度 + CRC-16/MODBUS，详见 [docs/protocol.md](docs/protocol.md)
- 流式解帧：处理粘包、半包、帧头前垃圾字节、假帧头、CRC 错误和半包超时
- 三种传输方式：串口、TCP（自定义协议），Modbus TCP（主站轮询保持寄存器、写寄存器下发指令）；统一抽象为 `ITelemetrySource`，界面一键切换，连接中切换自动重连
- TCP 与 Modbus 断线后按指数退避自动重连
- 采集线程与 UI 线程分离：接收线程写 `Channel` 队列，UI 每 50 ms 批量消费
- 指令按序号匹配应答，1 秒超时重发，最多 3 次
- 通信统计：收包率、丢包数、CRC 错误数、丢弃字节数、心跳
- 实时曲线：温度、电压、电流、三轴姿态四宫格，滑动时间窗口可调，可暂停后缩放平移查看历史；只保留最近 10 分钟数据，长时间运行内存稳定
- 状态指示灯：链路、心跳、载荷、加热器、低电压、姿态异常
- 原始帧 Hex 面板：收发方向、命令字、完整字节，可隐藏心跳帧
- 双向心跳：每秒下发一次；3 秒未收到下位机心跳判定链路异常，TCP 下主动断开触发重连（应对对端掉电等半开连接）
- 数据存储：SQLite（WAL 模式），后台服务每 500 ms 或满 200 条批量写一次事务；接收线程只入队不阻塞；数据库不可用时只停用记录，采集照常；退出时等队列写完再关闭
- 阈值告警：温度、电压、电流、姿态四条规则，连续 N 点越限才触发（防噪声），恢复需超过回差（防抖动），告警和恢复各报一次；阈值可在界面上修改
- 历史回放：按时间段查询，整段曲线显示（数据量大时数据库端等间隔抽稀），附统计、告警记录、指令记录；导出 CSV（UTF-8 BOM，Excel 直接打开）
- 模拟下位机：正弦波 + 噪声生成数据，支持自定义协议（串口 / TCP，可注入丢帧、误码、拆包）和 Modbus TCP 从站两种模式

## 项目结构

```text
TelemetryStation/
├── docs/protocol.md                    # 协议说明
├── src/
│   ├── TelemetryStation.Core/          # 模型与接口，无外部依赖
│   ├── TelemetryStation.Protocol/      # 组帧、解帧、CRC、负载编解码
│   ├── TelemetryStation.Infrastructure/# 串口/TCP 传输、采集服务、指令服务
│   ├── TelemetryStation.App/           # WPF 界面（MVVM）
│   └── TelemetryStation.Simulator/     # 模拟下位机（控制台）
└── tests/
    ├── TelemetryStation.Protocol.Tests/       # 协议层单元测试
    └── TelemetryStation.Infrastructure.Tests/ # 告警规则、SQLite、批量写库、CSV 测试
```

依赖方向：App → Infrastructure → Protocol → Core。Protocol 和 Core 不引用任何 UI 或 IO 库，可以独立做单元测试。

数据库和日志位置：`%LocalAppData%\TelemetryStation\`（`telemetry.db`、`logs/`）。

## 技术栈

| 层面 | 选型 |
| --- | --- |
| 运行时 | .NET 8 |
| UI | WPF + CommunityToolkit.Mvvm |
| 依赖注入 / 日志 | Microsoft.Extensions.Hosting + Serilog |
| 通信 | System.IO.Ports、System.Net.Sockets、NModbus |
| 曲线 | ScottPlot.WPF |
| 存储 | SQLite（Microsoft.Data.Sqlite + Dapper） |
| 测试 | xUnit |

## 快速开始

需要 Windows + Visual Studio 2022（或 .NET 8 SDK）。

```bash
# 运行单元测试
dotnet test

# 方式一：TCP 模拟（不需要任何额外软件）
dotnet run --project src/TelemetryStation.Simulator -- --tcp 9000
# 然后启动 App，选择 TCP，127.0.0.1:9000，点击连接

# 方式二：虚拟串口（安装 com0com，建一对互联串口，如 COM3 ↔ COM4）
dotnet run --project src/TelemetryStation.Simulator -- --port COM4
# App 选择串口 COM3 连接

# 方式三：Modbus TCP 从站
dotnet run --project src/TelemetryStation.Simulator -- --modbus 5020
# App 选择 Modbus TCP，127.0.0.1:5020，从站地址 1

# 故障注入：5% 丢帧、5% 误码、拆包发送
dotnet run --project src/TelemetryStation.Simulator -- --tcp 9000 --drop 0.05 --corrupt 0.05 --split
```

## 发布

```powershell
# 本地打包：输出 artifacts/TelemetryStation-win-x64.zip（自包含单文件 exe）
./scripts/publish.ps1 -Version 1.0.0

# 正式发布（二选一）：GitHub 网页 Actions → Release → Run workflow 填版本号；或推送标签
git tag v1.0.0
git push origin v1.0.0
```

## 开发进度

- [x] 阶段 1：协议层 + 单元测试
- [x] 阶段 2：模拟下位机（串口 / TCP，故障注入）
- [x] 阶段 3：通信层 + 采集服务 + 指令服务（基础版）
- [x] 阶段 4：WPF 界面完善（ScottPlot 实时曲线、状态指示灯、Hex 日志、心跳检测）
- [x] 阶段 5：SQLite 存储、阈值告警、历史回放与 CSV 导出
- [x] 阶段 6：Modbus TCP 接入、一键切换传输方式、打包发布（推送 `v*` 标签自动发布 Release）

## License

MIT
