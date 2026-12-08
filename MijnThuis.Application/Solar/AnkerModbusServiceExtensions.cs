using Microsoft.Extensions.Logging;
using MijnThuis.Contracts.Solar;
using MijnThuis.Integrations.Solar;

namespace MijnThuis.Application.Solar;

internal static class AnkerModbusServiceExtensions
{
    public static async Task<AnkerBatteryOverview?> TryGetOverview(this IAnkerModbusService ankerModbusService, ILogger logger)
    {
        try
        {
            return await ankerModbusService.GetOverview();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Anker SOLIX battery data is unavailable; continuing without it");
            return null;
        }
    }

    /// <summary>
    /// House consumption is whatever remains of solar production and grid import after the SolarEdge battery,
    /// the grid export and the AC-coupled Anker battery have taken their share. The SolarEdge consumption value
    /// cannot be used: it is clamped at zero, which hides power the Anker battery sends to the grid or to the
    /// SolarEdge battery.
    /// </summary>
    public static decimal CalculateHouseConsumption(this SolarOverview solarOverview, AnkerBatteryOverview? ankerOverview)
    {
        var housePower = solarOverview.CurrentSolarPower
            - solarOverview.CurrentBatteryPower
            - solarOverview.CurrentGridPower
            - (ankerOverview?.CurrentAcPower ?? 0M);

        return Math.Max(0M, housePower);
    }

    public static void MapAnkerBattery(this GetSolarOverviewResponse response, AnkerBatteryOverview? ankerOverview)
    {
        if (ankerOverview is null)
        {
            return;
        }

        response.HasAnkerBattery = true;
        response.CurrentAnkerBatteryPower = ankerOverview.CurrentAcPower / 1000M;
        response.AnkerBatteryLevel = (int)Math.Round(ankerOverview.BatteryLevel);
        response.AnkerBatteryHealth = (int)Math.Round(ankerOverview.BatteryHealth);
    }
}
