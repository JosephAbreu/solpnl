using SolPnl.Contracts.Models;
using SolPnl.Core.Site;

namespace SolPnl.Core.Tests;

public class BatteryEnergyTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 31, 0, 0, 0, TimeSpan.Zero);

    /// <summary>An hour at a steady power.</summary>
    private static List<HistoryPoint> Hour(double watts) =>
        Enumerable.Range(0, 60).Select(i => new HistoryPoint(T0.AddMinutes(i), watts)).ToList();

    [Theory]
    [InlineData(3199, 0, 408, 3760, 3199, 0, 3199)]       // at night, all from the grid (live readings)
    [InlineData(2000, 3000, 1000, 0, 2000, 0, 0)]         // spare solar covers it
    [InlineData(2000, 1500, 1000, 1600, 2000, 0, 1500)]   // spare solar covers 500 W of it
    [InlineData(2000, 500, 1000, 2600, 2000, 0, 2000)]    // no spare solar: the home uses it all
    [InlineData(2000, 1500, 1000, 1200, 2000, 0, 1200)]   // never more than the grid supplied
    [InlineData(1000, 0, 0, -200, 1000, 0, 0)]            // exporting
    [InlineData(-6940, 0, 6542, 0, 0, 6940, 0)]           // running the home from the battery
    public void SplitsCharging_BetweenSolarAndGrid(double battery, double solar, double load, double grid,
        double charge, double discharge, double fromGrid)
    {
        var e = BatteryEnergy.Calculate(Hour(battery), Hour(solar), Hour(load), Hour(grid));
        Assert.Equal(new BatteryEnergy(charge, discharge, fromGrid), e);
    }

    [Fact]
    public void AddsUpDevices_MinuteByMinute()
    {
        // The inverter reports solar and load, another device the battery and the grid; charging starts half way.
        var battery = Hour(3000).Skip(30);
        var e = BatteryEnergy.Calculate(battery, Hour(1000).Concat(Hour(1000)), Hour(500), Hour(5000));
        Assert.Equal(new BatteryEnergy(1500, 0, 750), e);
    }

    [Fact]
    public void WithoutReadings_SaysSo()
    {
        Assert.Null(BatteryEnergy.Calculate([], Hour(1000), Hour(500), Hour(0)));
        Assert.Null(BatteryEnergy.Calculate(Hour(2000), Hour(0), Hour(500), [])!.GridChargeWh);
    }
}
