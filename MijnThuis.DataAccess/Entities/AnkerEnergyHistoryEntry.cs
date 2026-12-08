namespace MijnThuis.DataAccess.Entities;

/// <summary>
/// Energy (Wh) that went into and came out of the AC port of the Anker battery during one quarter-hour.
/// The Anker battery sits behind the SolarEdge meter, so this is needed to correct the SolarEdge consumption.
/// </summary>
public class AnkerEnergyHistoryEntry
{
    public Guid Id { get; set; }
    public long SysId { get; set; }
    public DateTime Date { get; set; }
    public decimal ChargeEnergy { get; set; }
    public decimal DischargeEnergy { get; set; }
    public DateTime DataCollected { get; set; }
}
