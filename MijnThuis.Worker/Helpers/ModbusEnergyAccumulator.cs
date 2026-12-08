using MijnThuis.DataAccess.Entities;
using MijnThuis.Integrations.Solar;

namespace MijnThuis.Worker.Helpers;

// ════════════════════════════════════════════════════════════════════════════════════════════════
//  MODBUS ENERGY ACCUMULATOR  (driven by ModbusEnergyHistoryWorker)
// ════════════════════════════════════════════════════════════════════════════════════════════════
//
//  PURPOSE
//  ───────
//  Turns instantaneous Modbus power readings (W) into quarter-hour energy entries (Wh) with the
//  same layout as the SolarEdge energy history (SOLAR_ENERGY_HISTORY), so the home battery
//  charging schedule (average consumption profile) keeps working without the SolarEdge API.
//
//  WHEN
//  ────
//  The worker reads the Modbus bulk overview every 1 minute and calls AddSample(now, data).
//  One accumulator instance lives for the lifetime of the worker (state is in memory only).
//
//      AddSample(t, data)
//        1. previous sample exists AND 0 < (t − previous) ≤ 5 min ?
//             YES → integrate the PREVIOUS sample's power over [previous, t]
//             NO  → nothing integrated (first sample after start, or a gap > 5 min)
//        2. remember (t, data) as the previous sample
//        3. return every slot that has fully ended (slotStart + 15 min ≤ t)
//
//      The worker stores each returned slot, UNLESS a row with the same Date already exists
//      (SolarEdge data, or an earlier run, always wins — rows are never overwritten).
//
//  INTEGRATION (zero-order hold, split on quarter-hour boundaries)
//  ───────────────────────────────────────────────────────────────
//  The power of a sample is assumed constant until the next sample arrives. When that interval
//  crosses a quarter-hour boundary, it is split and each part goes to its own slot:
//
//           slot 10:00                      │ slot 10:15
//      ─────────────────────────────────────┼──────────────────────────────►
//                              10:14:30     │          10:15:30
//                                 ● ─ ─ ─ ─ ┼ ─ ─ ─ ─ ─ ─ ●
//                                 sample n  │           sample n+1
//                                 P = 2000 W│
//                                 ◄─ 30 s ─►│◄─ 30 s ──►
//                       10:00 += 2000 W × 30 s ≈ 16.7 Wh
//                                           │  10:15 += 2000 W × 30 s ≈ 16.7 Wh
//
//      At 10:15:30 slot 10:00 is complete → it is returned, values rounded to 3 decimals and
//      DataCollected = 10:15:30.
//
//  POWER FLOW SPLIT (per sample)
//  ─────────────────────────────
//  Modbus sign conventions: battery power > 0 = charging,   < 0 = discharging
//                           grid power    > 0 = exporting,  < 0 = importing
//
//      production = max(0, solar)            battery charge    = max(0,  battery)
//      consumption = max(0, consumption)     battery discharge = max(0, −battery)
//      export = max(0, grid)                 import            = max(0, −grid)
//
//      Consumption is covered in this priority order:      Production goes in this order:
//
//        consumption ──► 1. from SOLAR   (≤ production)      production ──► 1. to HOME    (= from solar)
//                    ──► 2. from BATTERY (≤ discharge)                  ──► 2. to BATTERY (≤ charge)
//                    ──► 3. from GRID    (≤ import)                     ──► 3. to GRID    (≤ export)
//
//        ImportToBattery = import − consumption from grid   (grid energy not used by the house)
//
//      Example: solar 3000 W, consumption 1000 W, battery +1500 W, grid +500 W
//        ConsumptionFromSolar 1000 │ ProductionToHome 1000 │ ProductionToBattery 1500
//        ProductionToGrid      500 │ Import 0              │ ImportToBattery 0
//
//  EDGE CASES
//  ──────────
//  • Worker (re)start in the middle of a quarter-hour → that first slot only contains the energy
//    from the first sample's timestamp onwards (e.g. start at 10:07 → slot 10:00 only holds
//    10:07–10:15), and is stored as such if no SolarEdge row exists.
//  • Gap > 5 min between samples (Modbus failure) → that gap is NOT counted; the slot is too low.
//  • Slots still in progress at shutdown are lost.
//
// ════════════════════════════════════════════════════════════════════════════════════════════════
public class ModbusEnergyAccumulator
{
    public static readonly TimeSpan SlotDuration = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan MaxSampleGap = TimeSpan.FromMinutes(5);

    private readonly Dictionary<DateTime, SolarEnergyHistoryEntry> _slots = new();
    private (DateTime Timestamp, ModbusDataSet Data)? _previous;

    public IReadOnlyList<SolarEnergyHistoryEntry> AddSample(DateTime timestamp, ModbusDataSet data)
    {
        if (_previous is { } previous && timestamp > previous.Timestamp && timestamp - previous.Timestamp <= MaxSampleGap)
        {
            Integrate(previous.Timestamp, timestamp, previous.Data);
        }

        _previous = (timestamp, data);

        return FlushCompletedSlots(timestamp);
    }

    public static DateTime GetSlotStart(DateTime timestamp)
    {
        return new DateTime(timestamp.Ticks - timestamp.Ticks % SlotDuration.Ticks, timestamp.Kind);
    }

    private void Integrate(DateTime from, DateTime to, ModbusDataSet data)
    {
        var flows = PowerFlows.From(data);
        var segmentStart = from;

        while (segmentStart < to)
        {
            var slotStart = GetSlotStart(segmentStart);
            var segmentEnd = slotStart + SlotDuration < to ? slotStart + SlotDuration : to;
            var hours = (decimal)(segmentEnd - segmentStart).TotalHours;

            if (!_slots.TryGetValue(slotStart, out var slot))
            {
                slot = new SolarEnergyHistoryEntry { Id = Guid.NewGuid(), Date = slotStart };
                _slots[slotStart] = slot;
            }

            slot.Production += flows.Production * hours;
            slot.ProductionToHome += flows.ProductionToHome * hours;
            slot.ProductionToBattery += flows.ProductionToBattery * hours;
            slot.ProductionToGrid += flows.ProductionToGrid * hours;
            slot.Consumption += flows.Consumption * hours;
            slot.ConsumptionFromSolar += flows.ConsumptionFromSolar * hours;
            slot.ConsumptionFromBattery += flows.ConsumptionFromBattery * hours;
            slot.ConsumptionFromGrid += flows.ConsumptionFromGrid * hours;
            slot.Import += flows.Import * hours;
            slot.Export += flows.Export * hours;
            slot.ImportToBattery += flows.ImportToBattery * hours;

            segmentStart = segmentEnd;
        }
    }

    private IReadOnlyList<SolarEnergyHistoryEntry> FlushCompletedSlots(DateTime timestamp)
    {
        var completed = _slots
            .Where(x => x.Key + SlotDuration <= timestamp)
            .OrderBy(x => x.Key)
            .Select(x => x.Value)
            .ToList();

        foreach (var slot in completed)
        {
            _slots.Remove(slot.Date);
            slot.DataCollected = timestamp;
            slot.Production = Round(slot.Production);
            slot.ProductionToHome = Round(slot.ProductionToHome);
            slot.ProductionToBattery = Round(slot.ProductionToBattery);
            slot.ProductionToGrid = Round(slot.ProductionToGrid);
            slot.Consumption = Round(slot.Consumption);
            slot.ConsumptionFromSolar = Round(slot.ConsumptionFromSolar);
            slot.ConsumptionFromBattery = Round(slot.ConsumptionFromBattery);
            slot.ConsumptionFromGrid = Round(slot.ConsumptionFromGrid);
            slot.Import = Round(slot.Import);
            slot.Export = Round(slot.Export);
            slot.ImportToBattery = Round(slot.ImportToBattery);
        }

        return completed;
    }

    private static decimal Round(decimal value) => Math.Round(value, 3);

    // Modbus sign conventions: battery power > 0 is charging, grid power > 0 is export.
    private readonly record struct PowerFlows(
        decimal Production,
        decimal ProductionToHome,
        decimal ProductionToBattery,
        decimal ProductionToGrid,
        decimal Consumption,
        decimal ConsumptionFromSolar,
        decimal ConsumptionFromBattery,
        decimal ConsumptionFromGrid,
        decimal Import,
        decimal Export,
        decimal ImportToBattery)
    {
        public static PowerFlows From(ModbusDataSet data)
        {
            var production = Math.Max(0M, data.CurrentSolarPower);
            var consumption = Math.Max(0M, data.CurrentConsumptionPower);
            var batteryCharge = Math.Max(0M, data.CurrentBatteryPower);
            var batteryDischarge = Math.Max(0M, -data.CurrentBatteryPower);
            var export = Math.Max(0M, data.CurrentGridPower);
            var import = Math.Max(0M, -data.CurrentGridPower);

            var consumptionFromSolar = Math.Min(consumption, production);
            var consumptionFromBattery = Math.Min(consumption - consumptionFromSolar, batteryDischarge);
            var consumptionFromGrid = Math.Min(consumption - consumptionFromSolar - consumptionFromBattery, import);

            var productionToHome = consumptionFromSolar;
            var productionToBattery = Math.Min(production - productionToHome, batteryCharge);
            var productionToGrid = Math.Min(production - productionToHome - productionToBattery, export);

            return new PowerFlows(
                production,
                productionToHome,
                productionToBattery,
                productionToGrid,
                consumption,
                consumptionFromSolar,
                consumptionFromBattery,
                consumptionFromGrid,
                import,
                export,
                import - consumptionFromGrid);
        }
    }
}
