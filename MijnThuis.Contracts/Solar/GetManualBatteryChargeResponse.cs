namespace MijnThuis.Contracts.Solar;

public class GetManualBatteryChargeResponse
{
    public bool IsCharging { get; set; }
    public DateTime ChargeUntil { get; set; }
}
