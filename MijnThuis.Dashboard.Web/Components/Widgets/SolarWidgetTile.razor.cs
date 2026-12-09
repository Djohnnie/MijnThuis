using MijnThuis.Contracts.Car;
using MijnThuis.Contracts.Solar;
using MudBlazor;

namespace MijnThuis.Dashboard.Web.Components.Widgets;

public partial class SolarWidgetTile
{
    private readonly PeriodicTimer _periodicTimer = new(TimeSpan.FromSeconds(2));
    private bool _firstRefresh = true;

    public bool IsReady { get; set; }

    public decimal CurrentSolarPower { get; set; }
    public decimal CurrentBatteryPower { get; set; }
    public decimal CurrentGridPower { get; set; }
    public bool HasGridExportLimitation { get; set; }
    public decimal CurrentHomePower { get; set; }
    public bool IsCarCharging { get; set; }
    public int CurrentCarBattery { get; set; }
    public int CurrentCarAmps { get; set; }
    public decimal CurrentCarPower { get; set; }
    public int BatteryLevel { get; set; }
    public bool HasAnkerBattery { get; set; }
    public decimal CurrentAnkerBatteryPower { get; set; }
    public int AnkerBatteryLevel { get; set; }
    public bool IsManuallyCharging => _manualChargeUntil > DateTime.Now;
    public string ManualChargeRemaining => FormatRemaining(_manualChargeUntil - DateTime.Now);
    public string ManualChargeTitle => $"Thuisbatterij manueel laden tot {_manualChargeUntil:HH:mm}";

    private DateTime _manualChargeUntil = DateTime.MinValue;
    private DateTime _lastManualChargeRefresh = DateTime.MinValue;

    public Color AnkerBatteryColor => Math.Round(CurrentAnkerBatteryPower, 2) switch
    {
        0M => Color.Default,
        < 0M => Color.Secondary,
        _ => Color.Success
    };

    protected override Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender)
        {
            _ = RunTimer();
        }

        return base.OnAfterRenderAsync(firstRender);
    }

    private async Task RunTimer()
    {
        await RefreshData();
        _firstRefresh = false;

        while (await _periodicTimer.WaitForNextTickAsync())
        {
            await RefreshData();
        }
    }

    private async Task RefreshData()
    {
        try
        {
            var solarResponse = await Mediator.Send(new GetMinimalSolarOverviewQuery());
            var carResponse = _firstRefresh ? new GetCarOverviewResponse() : await Mediator.Send(new GetCarOverviewQuery());

            CurrentSolarPower = solarResponse.CurrentSolarPower;
            CurrentBatteryPower = solarResponse.CurrentBatteryPower;
            CurrentGridPower = solarResponse.CurrentGridPower;
            HasGridExportLimitation = solarResponse.HasExportLimitation;
            IsCarCharging = carResponse.IsChargingAtHome;
            CurrentCarBattery = carResponse.BatteryLevel;
            CurrentCarAmps = carResponse.ChargingAmps;
            CurrentCarPower = IsCarCharging ? (carResponse.ChargingAmps * 230 / 1000M) : 0M;
            CurrentHomePower = IsCarCharging ? solarResponse.CurrentConsumptionPower - (carResponse.ChargingAmps * 230 / 1000M) : solarResponse.CurrentConsumptionPower;
            BatteryLevel = solarResponse.BatteryLevel;
            HasAnkerBattery = solarResponse.HasAnkerBattery;
            CurrentAnkerBatteryPower = solarResponse.CurrentAnkerBatteryPower;
            AnkerBatteryLevel = solarResponse.AnkerBatteryLevel;

            if (DateTime.Now - _lastManualChargeRefresh > TimeSpan.FromSeconds(10))
            {
                var manualChargeResponse = await Mediator.Send(new GetManualBatteryChargeQuery());
                _manualChargeUntil = manualChargeResponse.IsCharging ? manualChargeResponse.ChargeUntil : DateTime.MinValue;
                _lastManualChargeRefresh = DateTime.Now;
            }

            IsReady = true;

            await InvokeAsync(StateHasChanged);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to refresh solar data");
        }
    }

    private static string FormatRemaining(TimeSpan remaining)
    {
        if (remaining <= TimeSpan.Zero)
        {
            return "0m";
        }

        var totalMinutes = (int)Math.Ceiling(remaining.TotalMinutes);
        var hours = totalMinutes / 60;
        var minutes = totalMinutes % 60;

        return hours > 0 ? $"{hours}u {minutes:D2}m" : $"{minutes}m";
    }

    public void Dispose()
    {
        _periodicTimer?.Dispose();
    }
}