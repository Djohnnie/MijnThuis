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
            IsReady = true;

            await InvokeAsync(StateHasChanged);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to refresh solar data");
        }
    }

    public void Dispose()
    {
        _periodicTimer?.Dispose();
    }
}