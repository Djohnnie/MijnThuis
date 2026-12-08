using Djohnnie.AnkerSolix.ModBus.TCP.Enums;

namespace MijnThuis.ModbusProxy.Api.Models;

/// <summary>
/// Power values follow the SolarEdge conventions used throughout MijnThuis:
/// CurrentBatteryPower is positive when charging, CurrentGridPower is positive when feeding into the grid.
/// </summary>
public record AnkerModbusDataSet
{
    public PlantStatus PlantStatus { get; init; }
    public BatteryStatus BatteryStatus { get; init; }
    public decimal CurrentBatteryPower { get; init; }
    public decimal CurrentGridPower { get; init; }
    public decimal CurrentActivePower { get; init; }
    public decimal CurrentLoadPower { get; init; }
    public decimal CurrentThirdPartyPvPower { get; init; }
    public decimal? RechargeablePower { get; init; }
    public decimal? DischargeablePower { get; init; }
    public decimal BatteryLevel { get; init; }
    public decimal BatteryHealth { get; init; }
    public decimal TotalPvGeneration { get; init; }
    public decimal TotalBatteryChargeEnergy { get; init; }
    public decimal TotalBatteryDischargeEnergy { get; init; }
    public decimal TotalLoadConsumptionEnergy { get; init; }
    public decimal TotalPurchasedEnergy { get; init; }
    public decimal TotalFeedInEnergy { get; init; }
    public int NumberOfPcs { get; init; }
    public int NumberOfAvailablePcs { get; init; }
    public DateTimeOffset? SystemTime { get; init; }
    public WorkMode WorkMode { get; init; }
    public decimal ActivePowerControl { get; init; }
    public bool HasExportLimitation { get; init; }
    public decimal ExportPowerLimitation { get; init; }
    public int ChargeLimitSoc { get; init; }
    public int DischargeLimitSoc { get; init; }
    public int ReserveSoc { get; init; }
    public bool IsBackupReserveEnabled { get; init; }
}
