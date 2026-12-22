namespace EssMonitor.Core;

/// <summary>
/// 储能柜的电池布局：240 节 280Ah 磷酸铁锂电芯串联（1P240S），分 5 个电池包，每包 48 节、12 个温度点。
/// 标称 768 V / 215 kWh，是工商业储能一体柜的常见规格，配 100 kW PCS。
/// </summary>
public static class PackLayout
{
    public const int PackCount = 5;
    public const int CellsPerPack = 48;
    public const int CellCount = PackCount * CellsPerPack;

    public const int TemperaturesPerPack = 12;
    public const int TemperatureCount = PackCount * TemperaturesPerPack;

    public const double CapacityAh = 280;
    public const double NominalCellVoltage = 3.2;
    public const double RatedPowerKw = 100;

    public const double RatedEnergyKwh = CellCount * NominalCellVoltage * CapacityAh / 1000;

    /// <summary>把 0 开始的电芯下标写成人看的编号，如 "2#包 第 7 节"。</summary>
    public static string DescribeCell(int index) => $"{index / CellsPerPack + 1}#包 第 {index % CellsPerPack + 1} 节";
}
