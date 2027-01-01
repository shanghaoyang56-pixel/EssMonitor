# EssMonitor 储能监控上位机

[![CI](https://github.com/shanghaoyang56-pixel/EssMonitor/actions/workflows/ci.yml/badge.svg)](https://github.com/shanghaoyang56-pixel/EssMonitor/actions/workflows/ci.yml)

面向工商业储能柜（215 kWh / 100 kW，240 节磷酸铁锂电芯）的 C# WPF 上位机：通过 **CAN** 采集 BMS 数据，通过 **Modbus TCP / RTU** 控制 PCS（储能变流器），通过 **MQTT** 上报云平台，实现监控、启停、功率调度、告警保护、收益统计和历史查询。

仓库自带一个模拟储能柜，不需要硬件就能完整运行。**项目目前只对接过这个模拟器，没有接过真实的 BMS、PCS 或 USB-CAN 适配器。**

![总览](docs/images/overview.png)

## 功能

- **BMS 通信（CAN）**：SLCAN 协议收发 29 位扩展帧，可走 TCP 或 USB-CAN 串口；按 DBC 文件解析信号，更换 BMS 时换一份 DBC 即可；用生命计数统计丢帧，断线自动重连
- **PCS 和电表通信（Modbus）**：可走网口（TCP）或 RS485 串口（RTU），两台设备可以共用一条 RS485 总线；周期读取测量区，写寄存器实现启停和功率设定；寄存器表是 JSON 文件，更换 PCS 或电表时换一份即可
- **通信看门狗**：上位机崩溃、卡死或断网后，PCS 收不到心跳会自行停机，不会按最后的功率一直运行
- **启停流程**：检查 → 合接触器 → 启动 PCS → 给功率；停机顺序相反，电流没降下来不分闸
- **功率调度**：手动设定，或按削峰填谷计划自动充放电；实际下发功率受 PCS 额定功率、BMS 允许电流、SOC 范围限制
- **防逆流与需量控制**：接入并网点电表后，放电功率不超过厂区负荷，不向电网倒送；充电时从电网取电的总功率不超过需量上限
- **两级告警**：一级只提示，二级自动保护停机并锁定，故障消除后人工复位；带触发延时和恢复回差
- **电芯监视**：240 节电压按偏离平均值着色，快速找到异常电芯
- **一致性分析**：记录全部电芯的历史电压，找出长期偏离平均值、偏差还在扩大的电芯
- **电量收益**：按天统计充放电量、综合效率和分时电价下的峰谷收益
- **云平台上报（MQTT）**：断网时缓存在本地，恢复后按顺序补传；用遗嘱消息标识站点离线
- **历史**：SQLite 存储采样、告警和操作记录，支持按时间查询、导出 CSV 和自动清理过期数据
- **能量流图**：总览页用动画显示电网、厂区负荷和储能之间的功率流向
- **CAN 报文页**：按 ID 汇总收发报文，显示周期、原始数据和 DBC 解析结果；可录制为 ASC 文件，用 CANoe、CANalyzer 等工具打开

| 电芯 | 过压保护停机 |
| --- | --- |
| ![电芯](docs/images/cells.png) | ![故障](docs/images/fault-overview.png) |
| **电量收益（演示数据）** | **电芯一致性分析** |
| ![收益](docs/images/energy.png) | ![一致性](docs/images/cell-analysis.png) |
| **削峰填谷计划** | **CAN 报文** |
| ![计划](docs/images/schedule.png) | ![CAN](docs/images/can.png) |

界面有深色和浅色两种主题，点左下角切换，下次启动时保持：

![浅色主题](docs/images/overview-light.png)

## 快速开始

需要 Windows 10/11 和 [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)。

```powershell
git clone https://github.com/shanghaoyang56-pixel/EssMonitor.git
cd EssMonitor

# 终端 1：模拟储能柜（SOC 变化加快 60 倍）
dotnet run --project src/EssMonitor.Simulator -- --speed 60 --mqtt 1883

# 终端 2：上位机
dotnet run --project src/EssMonitor.App
```

点“连接”，左下角 BMS 和 PCS 显示“在线”后点“启动”，填入功率（放电为正，充电为负）后点“下发”。

### 演示防逆流

在“设置”里勾选“已接电表”，保存后重新连接。模拟器的厂区负荷默认 120 kW，换成 60 kW 再要求放电 80 kW，会看到实际只下发约 55 kW：

```powershell
dotnet run --project src/EssMonitor.Simulator -- --load 60
```

`--fault load-drop` 会让负荷突然降到 20%，可以观察功率跟着降下来的过程。

要试 RS485，用一对虚拟串口（如 com0com 建的 COM7、COM8），模拟器加 `--rs485 COM7:9600`，上位机选 COM8，步骤见 [docs/hardware.md](docs/hardware.md)。

### 演示云平台上报

`--mqtt 1883` 会让模拟器同时充当云平台：在“设置”里启用 MQTT 并保存，模拟器窗口会打印收到的数据。关掉模拟器再打开，可以看到断网期间的数据被补传。

### 演示故障

```powershell
dotnet run --project src/EssMonitor.Simulator -- --fault cell-ov --fault-after 30
```

| 参数 | 现象 |
| --- | --- |
| `cell-ov` | 一节电芯电压升高，触发过压保护停机 |
| `imbalance` | 单体压差变大 |
| `over-temp` | 电池温度升高 |
| `insulation` | 绝缘电阻下降 |
| `bms-silent` | BMS 停止发送报文，触发通信中断保护 |
| `bms-partial` | BMS 只停发极值和告警报文，状态报文照常，触发数据不完整保护 |
| `pcs-fault` | PCS 上报故障 |
| `load-drop` | 厂区负荷突然降到 20%，启用防逆流时储能跟着降功率，不停机 |

`--dbc 文件` 可以让模拟的 BMS 换一份 DBC，验证不改代码适配其他厂家。

`--pcs-map 文件`、`--meter-map 文件` 同理，用来更换 PCS 和电表的寄存器表。仓库里有两份虚构的例子：

```powershell
dotnet run --project src/EssMonitor.Simulator -- --pcs-map docs/maps/pcs-example.json --meter-map docs/maps/meter-example.json
```

再到上位机的“设置 → Modbus 寄存器表”里选同样的文件，保存后连接。写法见 [docs/protocol.md](docs/protocol.md#4-更换-pcs-和电表的寄存器表)。

`--corrupt 0.05` 可以随机损坏 5% 的 CAN 报文，`--help` 查看全部选项。

## 架构

```
          ┌──────────── EssMonitor.App (WPF, MVVM) ────────────┐
          │  定时读取状态刷新界面，把用户操作交给 EssStation         │
          └───────────────────────┬────────────────────────────┘
                                  │
          ┌───────────── EssMonitor.Infrastructure ────────────┐
          │  EssStation：状态机、调度、保护（200 ms 主循环）         │
          │   ├─ BmsClient ── SlcanBus（TCP / 串口）              │
          │   ├─ PcsClient、MeterClient ── NModbus             │
          │   ├─ AlarmEngine / PowerLimiter / GridLimiter      │
          │   └─ 事件 → EssRecorder → SQLite → 报表 / 一致性分析    │
          │           └─ MqttUplink → 本地队列 → 云平台          │
          └───────────┬──────────────────────────┬─────────────┘
                 CAN 报文                    Modbus TCP / RTU
          ┌───────────┴──────────────────────────┴─────────────┐
          │  EssMonitor.Simulator：电池模型 + BMS + PCS + 电表    │
          └────────────────────────────────────────────────────┘
```

| 项目 | 内容 |
| --- | --- |
| `EssMonitor.Core` | 数据模型、电池包布局 |
| `EssMonitor.Protocol` | SLCAN、DBC、BMS 报文、PCS 和电表寄存器，纯编解码，不涉及 IO |
| `EssMonitor.Infrastructure` | 通信、控制、告警、存储、分析、云平台上报、配置 |
| `EssMonitor.App` | WPF 界面 |
| `EssMonitor.Simulator` | 模拟储能柜和 MQTT 服务器，也被集成测试直接引用 |

报文和寄存器定义见 [docs/protocol.md](docs/protocol.md)。

## 几个设计点

- **不带载分闸**：接触器带载断开会拉弧，停机时先把功率降到 0、停 PCS，等电流小于 5 A 才分闸；等不到就报“未完全执行”并锁定，不强行分闸。
- **停机没做完会接着做**：停机途中断网，命令可能没送到。通信恢复后自动补完剩下的步骤；没停稳之前不喂看门狗，也不允许复位。
- **在线不等于数据可用**：BMS 状态报文还在、但极值或告警报文停更超过 5 秒，按二级告警停机，不拿旧电压判断过压。
- **下发功率不阻塞保护**：功率下发放在单独的任务里，PCS 卡住时告警判定和保护仍按 200 ms 运行。
- **超时后重建 Modbus 连接**：迟到的应答可能被当成下一次请求的结果，所以超时直接断开重连。
- **防逆流收紧快、放开慢**：负荷降低时立即降功率，升高时每秒只放开 10 kW。电表和 PCS 的读数不是同一时刻的，跟着一起放开会来回振荡。
- **电表断线不停机**：没有电表数据就不知道负荷，此时禁止放电（设了需量上限时也禁止充电），恢复后自动放开。
- **重启接管**：上位机在看门狗时限内重启，会沿用设备当前的功率设定，不会让它突然停机；超过时限则由 PCS 自行停机。
- **心跳由控制主循环产生**：不是单独开一个定时器发心跳，所以主循环卡死时看门狗也会动作。
- **电量取表底差值**：不对功率积分，上位机离线期间设备充放的电也不会漏算。
- **先落库再上报**：MQTT 消息收到确认后才从本地队列删除，断网和程序重启都不丢数据；代价是可能重复，由云端按时间戳去重。
- **只上报不远控**：云平台不能下发控制命令，避免把启停权限暴露到公网。
- **SOC 边界带回差**：到达上下限后要回来 2% 才重新允许充放电，避免反复启停。

## 测试

```powershell
dotnet test
```

共 167 个测试，其中 37 个是端到端测试：上位机通过真实的 TCP 连接控制模拟储能柜，覆盖启停、限功率、各类故障保护、停机中途断网、看门狗、防逆流和需量控制、更换 DBC 和寄存器表、断线重连；另有 6 个测试用内存里的 RS485 总线验证 PCS 和电表共线、干扰误码、应答迟到、单台掉线和拔掉转换器；MQTT 上报对接进程内的真实服务器，验证断网缓存、确认丢失和补传。CI 还会在 Windows 上打开界面，自动走一遍充放电、防逆流和过压保护流程并保存截图。

## 已知限制

- 上位机的保护不能代替 BMS 和 PCS 自身的硬件保护
- 防逆流靠软件调节，负荷骤降时会有短暂倒送（模拟器上约 2 秒，取决于 PCS 的降功率速度），不能代替电网公司要求的逆功率保护装置
- 需量按瞬时功率控制，比电费结算用的 15 分钟平均需量更严；负荷自身超过需量上限时只停止充电，不会主动放电
- 协议是为本项目设计的示例。对接真实 BMS 需要换 DBC，报文和信号名称要与内置的一致；单体电压和温度的分帧仍写在代码里
- PCS 和电表可以换寄存器表，但运行状态必须是单独一个寄存器，不支持按位组合的状态字；自带的示例寄存器表是虚构的，没有对接过真实设备
- 默认分时电价只是示例，不是任何地区的真实价格
- 串口 CAN 通道和 RS485（Modbus RTU）已实现，但没有用真实适配器验证，验证步骤见 [docs/hardware.md](docs/hardware.md)
- 只支持一台储能柜

## 技术栈

C# 12 / .NET 8、WPF、WPF-UI（Fluent 风格控件）、CommunityToolkit.Mvvm、ScottPlot、NModbus、MQTTnet、SQLite + Dapper、Serilog、xUnit

## 许可证

[MIT](LICENSE)
