using MijnThuis.DataAccess.Entities;

namespace MijnThuis.Worker.Helpers;

// ════════════════════════════════════════════════════════════════════════════════════════════════
//  ANKER ENERGY ACCUMULATOR  (driven by ModbusEnergyHistoryWorker, one sample per minute)
// ════════════════════════════════════════════════════════════════════════════════════════════════
//
//  Turns the Anker AC power (W, > 0 = charging, < 0 = discharging) into quarter-hour energy (Wh)
//  for ANKER_ENERGY_HISTORY. That table corrects the SolarEdge consumption history, because the
//  AC-coupled Anker battery sits behind the SolarEdge meter:
//
//      house consumption = SolarEdge consumption − Anker charge energy + Anker discharge energy
//
//  Works exactly like ModbusEnergyAccumulator:
//      • the power of a sample counts until the next sample (split on quarter-hour boundaries)
//      • a gap > 5 min between samples is not counted
//      • a slot is returned once it has fully ended, rounded to 3 decimals
//
//      Example: samples at 10:14 (+1200 W) and 10:15 (−600 W), next sample at 10:16
//        slot 10:00 ChargeEnergy    += 1200 W × 1 min = 20 Wh
//        slot 10:15 DischargeEnergy +=  600 W × 1 min = 10 Wh
//
// ════════════════════════════════════════════════════════════════════════════════════════════════
public class AnkerEnergyAccumulator
{
    private static readonly TimeSpan MaxSampleGap = TimeSpan.FromMinutes(5);

    private readonly Dictionary<DateTime, AnkerEnergyHistoryEntry> _slots = new();
    private (DateTime Timestamp, decimal AcPower)? _previous;

    public IReadOnlyList<AnkerEnergyHistoryEntry> AddSample(DateTime timestamp, decimal acPower)
    {
        if (_previous is { } previous && timestamp > previous.Timestamp && timestamp - previous.Timestamp <= MaxSampleGap)
        {
            Integrate(previous.Timestamp, timestamp, previous.AcPower);
        }

        _previous = (timestamp, acPower);

        return FlushCompletedSlots(timestamp);
    }

    private void Integrate(DateTime from, DateTime to, decimal acPower)
    {
        var segmentStart = from;

        while (segmentStart < to)
        {
            var slotStart = ModbusEnergyAccumulator.GetSlotStart(segmentStart);
            var slotEnd = slotStart + ModbusEnergyAccumulator.SlotDuration;
            var segmentEnd = slotEnd < to ? slotEnd : to;
            var energy = acPower * (decimal)(segmentEnd - segmentStart).TotalHours;

            if (!_slots.TryGetValue(slotStart, out var slot))
            {
                slot = new AnkerEnergyHistoryEntry { Id = Guid.NewGuid(), Date = slotStart };
                _slots[slotStart] = slot;
            }

            if (energy >= 0)
            {
                slot.ChargeEnergy += energy;
            }
            else
            {
                slot.DischargeEnergy -= energy;
            }

            segmentStart = segmentEnd;
        }
    }

    private IReadOnlyList<AnkerEnergyHistoryEntry> FlushCompletedSlots(DateTime timestamp)
    {
        var completed = _slots
            .Where(x => x.Key + ModbusEnergyAccumulator.SlotDuration <= timestamp)
            .OrderBy(x => x.Key)
            .Select(x => x.Value)
            .ToList();

        foreach (var slot in completed)
        {
            _slots.Remove(slot.Date);
            slot.DataCollected = timestamp;
            slot.ChargeEnergy = Math.Round(slot.ChargeEnergy, 3);
            slot.DischargeEnergy = Math.Round(slot.DischargeEnergy, 3);
        }

        return completed;
    }
}
