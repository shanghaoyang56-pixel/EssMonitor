using EssMonitor.Core.Models;

namespace EssMonitor.Simulator;

/// <summary>厂区负荷和并网点电表：并网点功率 = 负荷 − 储能放电功率，取电为正，倒送为负。线程安全。</summary>
public sealed class GridSite(double loadKw)
{
    private readonly object _lock = new();
    private readonly Random _random = new(7);
    private double _loadKw = loadKw;
    private double _power = loadKw;
    private double _imported;
    private double _exported;

    /// <summary>负荷基准值，实际值在它附近小幅波动。</summary>
    public double LoadKw
    {
        get { lock (_lock) { return _loadKw; } }
        set { lock (_lock) { _loadKw = value; } }
    }

    public void Step(double realSeconds, double speed, double essPowerKw)
    {
        lock (_lock)
        {
            _power = _loadKw + (_random.NextDouble() - 0.5) - essPowerKw;
            var energy = _power * realSeconds * speed / 3600;
            if (energy > 0)
            {
                _imported += energy;
            }
            else
            {
                _exported -= energy;
            }
        }
    }

    public MeterSnapshot GetMeter()
    {
        lock (_lock)
        {
            return new MeterSnapshot { PowerKw = _power, ImportedKwh = _imported, ExportedKwh = _exported };
        }
    }
}
