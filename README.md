# EssMonitor 储能监控上位机

[![CI](https://github.com/shanghaoyang56-pixel/EssMonitor/actions/workflows/ci.yml/badge.svg)](https://github.com/shanghaoyang56-pixel/EssMonitor/actions/workflows/ci.yml)

面向工商业储能柜（215 kWh / 100 kW，240 节磷酸铁锂电芯）的 C# WPF 上位机：通过 **CAN** 采集 BMS 数据，通过 **Modbus TCP** 控制 PCS（储能变流器），实现监控、启停、功率调度、告警保护和历史查询。

仓库自带一个模拟储能柜，不需要硬件就能完整运行。**项目目前只对接过这个模拟器，没有接过真实的 BMS、PCS 或 USB-CAN 适配器。**

![总览](docs/images/overview.png)

## 功能

- **BMS 通信（CAN）**：SLCAN 协议收发 29 位扩展帧，可走 TCP 或 USB-CAN 串口；按 DBC 文件解析信号；用生命计数统计丢帧，断线自动重连
- **PCS 通信（Modbus TCP）**：周期读取测量区，写寄存器实现启停和功率设定
- **启停流程**：检查 → 合接触器 → 启动 PCS → 给功率；停机顺序相反，电流没降下来不分闸
- **功率调度**：手动设定，或按削峰填谷计划自动充放电；实际下发功率受 PCS 额定功率、BMS 允许电流、SOC 范围限制
- **两级告警**：一级只提示，二级自动保护停机并锁定，故障消除后人工复位；带触发延时和恢复回差
- **电芯监视**：240 节电压按偏离平均值着色，快速找到异常电芯
- **历史**：SQLite 存储采样、告警和操作记录，支持按时间查询和导出 CSV
- **CAN 报文页**：按 ID 汇总收发报文，显示周期、原始数据和 DBC 解析结果

| 电芯 | 过压保护停机 |
| --- | --- |
| ![电芯](docs/images/cells.png) | ![故障](docs/images/fault-overview.png) |
| **削峰填谷计划** | **CAN 报文** |
| ![计划](docs/images/schedule.png) | ![CAN](docs/images/can.png) |

## 快速开始

需要 Windows 10/11 和 [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)。

```powershell
git clone https://github.com/shanghaoyang56-pixel/EssMonitor.git
cd EssMonitor

# 终端 1：模拟储能柜（SOC 变化加快 60 倍）
dotnet run --project src/EssMonitor.Simulator -- --speed 60

# 终端 2：上位机
dotnet run --project src/EssMonitor.App
```

点“连接”，两个状态灯变绿后点“启动”，填入功率（放电为正，充电为负）后点“下发”。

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
| `pcs-fault` | PCS 上报故障 |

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
          │   ├─ PcsClient ── NModbus                          │
          │   ├─ AlarmEngine / PowerLimiter / PowerSchedule    │
          │   └─ 事件 → EssRecorder → SQLite                    │
          └───────────┬──────────────────────────┬─────────────┘
                 CAN 报文                    Modbus TCP
          ┌───────────┴──────────────────────────┴─────────────┐
          │  EssMonitor.Simulator：电池模型 + BMS + PCS          │
          └────────────────────────────────────────────────────┘
```

| 项目 | 内容 |
| --- | --- |
| `EssMonitor.Core` | 数据模型、电池包布局 |
| `EssMonitor.Protocol` | SLCAN、DBC、BMS 报文、PCS 寄存器，纯编解码，不涉及 IO |
| `EssMonitor.Infrastructure` | 通信、控制、告警、存储、配置 |
| `EssMonitor.App` | WPF 界面 |
| `EssMonitor.Simulator` | 模拟储能柜，也被集成测试直接引用 |

报文和寄存器定义见 [docs/protocol.md](docs/protocol.md)。

## 几个设计点

- **不带载分闸**：接触器带载断开会拉弧，停机时先把功率降到 0、停 PCS，等电流小于 5 A 才分闸；等不到就报“未完全执行”并锁定，不强行分闸。
- **下发功率不阻塞保护**：功率下发放在单独的任务里，PCS 卡住时告警判定和保护仍按 200 ms 运行。
- **超时后重建 Modbus 连接**：迟到的应答可能被当成下一次请求的结果，所以超时直接断开重连。
- **重启接管**：上位机重启时如果设备还在运行，沿用当前功率设定，不会让设备突然停机。
- **SOC 边界带回差**：到达上下限后要回来 2% 才重新允许充放电，避免反复启停。

## 测试

```powershell
dotnet test
```

共 68 个测试，其中 12 个是端到端测试：上位机通过真实的 TCP 连接控制模拟储能柜，覆盖启停、限功率、各类故障保护、断线重连。CI 还会在 Windows 上打开界面，自动走一遍充放电和过压保护流程并保存截图。

## 已知限制

- 上位机的保护不能代替 BMS 和 PCS 自身的硬件保护
- 协议是为本项目设计的示例，对接真实设备需要替换 DBC 和寄存器表
- 串口 CAN 通道已实现，但没有用真实适配器验证
- 只支持一台储能柜

## 技术栈

C# 12 / .NET 8、WPF、CommunityToolkit.Mvvm、ScottPlot、NModbus、SQLite + Dapper、Serilog、xUnit

## 许可证

[MIT](LICENSE)
