using SolPnl.Contracts.Models;

namespace SolPnl.Core.Site;

/// <summary>Energy (Wh) into and out of the batteries, and how much of what went in came from the grid.</summary>
/// <param name="GridChargeWh">Null if nothing reported grid power while the batteries charged.</param>
public sealed record BatteryEnergy(double ChargeWh, double DischargeWh, double? GridChargeWh)
{
    /// <summary>
    /// Works it out minute by minute from 1-minute averages in W, across all devices. Solar runs the home first and
    /// charges with what's left; the rest of the charging is from the grid, up to what the grid supplied. It's the energy
    /// that reaches the battery: what the charger loses on the way isn't counted. Null without battery readings.
    /// </summary>
    /// <param name="battery">+ charging / - discharging.</param>
    /// <param name="grid">+ importing / - exporting.</param>
    public static BatteryEnergy? Calculate(IEnumerable<HistoryPoint> battery, IEnumerable<HistoryPoint> solar,
        IEnumerable<HistoryPoint> load, IEnumerable<HistoryPoint> grid)
    {
        // Charge and discharge are kept apart, so one battery charging another doesn't cancel out.
        var flows = battery.GroupBy(p => p.Timestamp)
            .Select(g => (Time: g.Key, In: g.Sum(p => Math.Max(0, p.Value)), Out: g.Sum(p => Math.Max(0, -p.Value))))
            .ToList();
        if (flows.Count == 0) return null;

        var solarAt = ByMinute(solar);
        var loadAt = ByMinute(load);
        var gridAt = ByMinute(grid);

        double charge = 0, discharge = 0, fromGrid = 0;
        var gridKnown = false;
        var charged = false;
        foreach (var (time, into, outOf) in flows)
        {
            charge += into / 60;
            discharge += outOf / 60;
            if (into <= 0) continue;
            charged = true;
            if (!gridAt.TryGetValue(time, out var imported)) continue;
            gridKnown = true;
            var spareSolar = Math.Max(0, solarAt.GetValueOrDefault(time) - loadAt.GetValueOrDefault(time));
            fromGrid += Math.Clamp(into - spareSolar, 0, Math.Max(0, imported)) / 60;
        }
        return new BatteryEnergy(Math.Round(charge, 1), Math.Round(discharge, 1),
            gridKnown || !charged ? Math.Round(fromGrid, 1) : null);
    }

    private static Dictionary<DateTimeOffset, double> ByMinute(IEnumerable<HistoryPoint> points) =>
        points.GroupBy(p => p.Timestamp).ToDictionary(g => g.Key, g => g.Sum(p => p.Value));
}
