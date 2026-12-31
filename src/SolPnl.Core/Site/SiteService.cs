using Microsoft.Extensions.Logging;
using SolPnl.Contracts.Models;
using SolPnl.Core.Devices;
using SolPnl.Core.Storage;

namespace SolPnl.Core.Site;

/// <summary>
/// Location-aware data: weather (logged as readings under <see cref="SiteDevices.Weather"/> so it gets history and
/// charts), weather alerts, per-day summaries (sun times, forecast vs actual temperatures, solar/load/grid energy)
/// and the insights built from them.
/// </summary>
public sealed class SiteService(
    SiteSettingsStore settings,
    PluginCatalog plugins,
    DaySummaryStore days,
    IReadingStore store,
    TimeProvider time,
    ILogger<SiteService> logger,
    DeviceRegistry? devices = null)
{
    private volatile WeatherReport? _weather;
    private volatile IReadOnlyList<WeatherAlert> _alerts = [];
    private string? _weatherForLocation;

    public WeatherReport? LastWeather => _weather;
    public IReadOnlyList<WeatherAlert> Alerts => _alerts;

    /// <summary>Fetches weather from the enabled provider, logs current conditions and records the forecast.</summary>
    public async Task RefreshWeatherAsync(CancellationToken ct = default)
    {
        var location = await settings.GetLocationAsync(ct);
        var provider = await plugins.WeatherProviderAsync(ct);
        if (location is null || provider is null)
        {
            _weather = null;
            return;
        }

        var report = await provider.GetWeatherAsync(location, ct);
        _weather = report;
        _weatherForLocation = LocationKey(location);

        if (report.Current is { } now) await LogConditionsAsync(provider.DisplayName, now, ct);

        // Keep each day's forecast as it stood before the day began (fill it in if it's missing), so a day's
        // forecast can be compared with what actually happened.
        var zone = SiteSettingsStore.Zone(location);
        foreach (var day in report.Daily)
        {
            var dayStart = SunCalculator.LocalMidnightUtc(day.Date, zone);
            var beforeDay = time.GetUtcNow() < dayStart;
            await days.UpdateAsync(day.Date, row =>
            {
                if (!beforeDay && row.ForecastHigh is not null) return;
                row.ForecastHigh = day.HighC;
                row.ForecastLow = day.LowC;
                row.ForecastIrradiation = day.IrradiationKwhM2;
            }, ct);
        }
    }

    public async Task RefreshAlertsAsync(CancellationToken ct = default)
    {
        var location = await settings.GetLocationAsync(ct);
        if (location is null)
        {
            _alerts = [];
            return;
        }

        var alerts = new List<WeatherAlert>();
        foreach (var provider in await plugins.AlertProvidersAsync(ct))
        {
            try
            {
                alerts.AddRange(await provider.GetAlertsAsync(location, ct));
            }
            // A request that times out is an OperationCanceledException too: only stop for it when SolPnl is stopping.
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning("Weather alerts from {Provider} failed: {Message}", provider.DisplayName, ex.Message);
            }
        }
        _alerts = alerts;
    }

    /// <summary>Recomputes yesterday's and today's sun times, actual temperatures and energy totals.</summary>
    public async Task UpdateDaySummariesAsync(CancellationToken ct = default)
    {
        var location = await settings.GetLocationAsync(ct);
        if (location is null) return;
        var zone = SiteSettingsStore.Zone(location);
        var today = Today(zone);

        var deviceIds = (await store.GetDevicesAsync(ct)).Select(d => d.DeviceId).Where(id => id != SiteDevices.Weather).ToList();
        foreach (var date in new[] { today.AddDays(-1), today })
        {
            var from = SunCalculator.LocalMidnightUtc(date, zone);
            var to = SunCalculator.LocalMidnightUtc(date.AddDays(1), zone).AddMilliseconds(-1);
            var sun = SunCalculator.Calculate(date, location.Latitude, location.Longitude, zone);
            var clearSky = SunCalculator.ClearSkyIrradiation(date, location.Latitude, location.Longitude, zone);

            var (high, low) = await TemperaturesAsync(date, zone, ct);

            var solar = await MinutesAsync(deviceIds, Metrics.PvPower, from, to, ct);
            var load = await MinutesAsync(deviceIds, Metrics.LoadPower, from, to, ct);
            var grid = await MinutesAsync(deviceIds, Metrics.GridPower, from, to, ct);
            var battery = BatteryEnergy.Calculate(await MinutesAsync(deviceIds, Metrics.BatteryPower, from, to, ct), solar, load, grid);

            await days.UpdateAsync(date, row =>
            {
                row.SunriseMs = sun.Sunrise?.ToUnixTimeMilliseconds();
                row.SunsetMs = sun.Sunset?.ToUnixTimeMilliseconds();
                row.ClearSkyIrradiation = clearSky;
                row.ActualHigh = high;
                row.ActualLow = low;
                row.SolarWh = EnergyWh(solar);
                row.LoadWh = EnergyWh(load);
                row.GridWh = EnergyWh(grid);
                row.BatteryChargeWh = battery?.ChargeWh;
                row.BatteryDischargeWh = battery?.DischargeWh;
                row.BatteryGridChargeWh = battery?.GridChargeWh;
            }, ct);
        }

        // Weather that was late to be summarised (see RollupMaintenance) can still complete the days before.
        for (var date = today.AddDays(-7); date < today.AddDays(-1); date = date.AddDays(1))
        {
            var (high, low) = await TemperaturesAsync(date, zone, ct);
            if (high is null || await days.GetAsync(date, ct) is not { } day || (day.ActualHighC >= high && day.ActualLowC <= low)) continue;
            await days.UpdateAsync(date, row =>
            {
                row.ActualHigh = Math.Max(row.ActualHigh ?? double.MinValue, high.Value);
                row.ActualLow = Math.Min(row.ActualLow ?? double.MaxValue, low!.Value);
            }, ct);
        }
    }

    public async Task<SiteOverview> GetOverviewAsync(CancellationToken ct = default)
    {
        var location = await settings.GetLocationAsync(ct);
        if (location is null)
            return new SiteOverview(null, null, null, null, null, null, null, null, [], []);

        var zone = SiteSettingsStore.Zone(location);
        var now = time.GetUtcNow();
        var today = Today(zone);
        var sunToday = SunCalculator.Calculate(today, location.Latitude, location.Longitude, zone);
        var sunTomorrow = SunCalculator.Calculate(today.AddDays(1), location.Latitude, location.Longitude, zone);

        // Ignore weather fetched for a previous location until the next refresh.
        var weather = _weatherForLocation == LocationKey(location) ? _weather : null;
        var tomorrowForecast = weather?.Daily.FirstOrDefault(d => d.Date == today.AddDays(1));

        var history = await days.GetRangeAsync(today.AddDays(-30), today, ct);
        var todaySummary = history.FirstOrDefault(d => d.Date == today);
        var pastDays = history.Where(d => d.Date < today).ToList();

        var insights = InsightCalculator.Compute(new InsightCalculator.Inputs(
            now, zone, sunToday, sunTomorrow, weather?.Hourly ?? [], tomorrowForecast,
            SunCalculator.ClearSkyIrradiation(today.AddDays(1), location.Latitude, location.Longitude, zone),
            pastDays, devices?.PvInputName ?? "string"));

        var pressureHistory = await store.GetHistoryAsync(SiteDevices.Weather, WeatherMetrics.Pressure,
            now.AddHours(-4), now, HistoryResolution.Raw, ct);
        var pressure = PressureTendency(pressureHistory.Points);

        return new SiteOverview(location, sunToday, sunTomorrow, weather?.Current, weather?.Source, weather?.RetrievedAt,
            todaySummary, tomorrowForecast, insights, _alerts, pressure);
    }

    private async Task LogConditionsAsync(string source, WeatherNow now, CancellationToken ct)
    {
        // Providers update current conditions every ~15 minutes; log each observation once.
        var latest = await store.GetLatestAsync(SiteDevices.Weather, ct);
        if (latest.Count > 0 && latest.Max(r => r.Timestamp) >= now.Time) return;

        var readings = new List<Reading>();
        void Add(string metric, double? value, string unit)
        {
            if (value is { } v) readings.Add(new Reading(SiteDevices.Weather, metric, v, unit, now.Time));
        }
        Add(WeatherMetrics.Temperature, now.TemperatureC, "°C");
        Add(WeatherMetrics.Humidity, now.HumidityPercent, "%");
        Add(WeatherMetrics.CloudCover, now.CloudCoverPercent, "%");
        Add(WeatherMetrics.WindSpeed, now.WindSpeedKmh, "km/h");
        Add(WeatherMetrics.Precipitation, now.PrecipitationMm, "mm");
        Add(WeatherMetrics.Irradiance, now.IrradianceWm2, "W/m²");
        Add(WeatherMetrics.Pressure, now.PressureHpa, "hPa");

        if (readings.Count > 0)
            await store.SaveAsync(new DeviceInfo(SiteDevices.Weather, source, "Weather", null, null), readings, ct);
    }

    /// <summary>The highest and lowest temperature logged on a local day, to 0.1 °C; null without any.</summary>
    private async Task<(double? High, double? Low)> TemperaturesAsync(DateOnly date, TimeZoneInfo zone, CancellationToken ct)
    {
        var from = SunCalculator.LocalMidnightUtc(date, zone);
        var to = SunCalculator.LocalMidnightUtc(date.AddDays(1), zone).AddMilliseconds(-1);
        var points = (await store.GetHistoryAsync(SiteDevices.Weather, WeatherMetrics.Temperature, from, to, HistoryResolution.Minute, ct)).Points;
        return points.Count == 0 ? (null, null)
            : (Math.Round(points.Max(p => p.Max ?? p.Value), 1), Math.Round(points.Min(p => p.Min ?? p.Value), 1));
    }

    /// <summary>Every device's 1-minute averages of a metric over [from, to].</summary>
    private async Task<IReadOnlyList<HistoryPoint>> MinutesAsync(IReadOnlyList<string> deviceIds, string metric, DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var points = new List<HistoryPoint>();
        foreach (var id in deviceIds)
            points.AddRange((await store.GetHistoryAsync(id, metric, from, to, HistoryResolution.Minute, ct)).Points);
        return points;
    }

    /// <summary>Energy (Wh) of 1-minute averages in W, summed across devices; null without any.</summary>
    private static double? EnergyWh(IReadOnlyList<HistoryPoint> minutes) =>
        minutes.Count == 0 ? null : Math.Round(minutes.Sum(p => p.Value) / 60.0, 1);

    /// <summary>Change of at least this much in 3 hours counts as rising/falling (barometric tendency).</summary>
    public const double TendencyThresholdHpa = 1.0;

    /// <summary>Change of at least this much in 3 hours counts as rapid (a strong sign of changing weather).</summary>
    public const double RapidThresholdHpa = 3.0;

    /// <summary>
    /// Latest pressure and its change from about 3 hours earlier (the reading closest to that time, within 45
    /// minutes). Null without readings; no change figure until 3 hours of history exist.
    /// </summary>
    public static PressureTrend? PressureTendency(IReadOnlyList<HistoryPoint> points)
    {
        if (points.Count == 0) return null;
        var latest = points.MaxBy(p => p.Timestamp)!;
        var target = latest.Timestamp.AddHours(-3);
        var earlier = points
            .Where(p => (p.Timestamp - target).Duration() <= TimeSpan.FromMinutes(45))
            .MinBy(p => (p.Timestamp - target).Duration());
        if (earlier is null) return new PressureTrend(latest.Value, null, "steady", false);

        var change = Math.Round(latest.Value - earlier.Value, 1);
        var tendency = change >= TendencyThresholdHpa ? "rising" : change <= -TendencyThresholdHpa ? "falling" : "steady";
        return new PressureTrend(latest.Value, change, tendency, Math.Abs(change) >= RapidThresholdHpa);
    }

    private DateOnly Today(TimeZoneInfo zone) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time.GetUtcNow(), zone).DateTime);

    private static string LocationKey(SiteLocation l) => $"{l.Latitude},{l.Longitude},{l.TimeZoneId}";
}
