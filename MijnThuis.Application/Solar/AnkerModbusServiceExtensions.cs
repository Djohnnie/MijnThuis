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
    /// The Anker battery is AC-coupled behind the SolarEdge grid meter, so the SolarEdge consumption
    /// includes Anker charging power and excludes Anker discharging power.
    /// </summary>
    public static decimal CorrectConsumption(this AnkerBatteryOverview? ankerOverview, decimal solarEdgeConsumptionPower)
    {
        return Math.Max(0M, solarEdgeConsumptionPower - (ankerOverview?.CurrentBatteryPower ?? 0M));
    }

    public static void MapAnkerBattery(this GetSolarOverviewResponse response, AnkerBatteryOverview? ankerOverview)
    {
        if (ankerOverview is null)
        {
            return;
        }

        response.HasAnkerBattery = true;
        response.CurrentAnkerBatteryPower = ankerOverview.CurrentBatteryPower / 1000M;
        response.AnkerBatteryLevel = (int)Math.Round(ankerOverview.BatteryLevel);
        response.AnkerBatteryHealth = (int)Math.Round(ankerOverview.BatteryHealth);
    }
}
