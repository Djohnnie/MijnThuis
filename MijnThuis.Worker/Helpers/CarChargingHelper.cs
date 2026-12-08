using MijnThuis.DataAccess.Entities;
using MijnThuis.DataAccess.Repositories;
using MijnThuis.Integrations.Car;
using MijnThuis.Integrations.Solar;

namespace MijnThuis.Worker.Helpers;

// ════════════════════════════════════════════════════════════════════════════════════════════════
//  CAR CHARGING HELPER  (driven by CarChargingWorker)
// ════════════════════════════════════════════════════════════════════════════════════════════════
//
//  PURPOSE
//  ───────
//  Starts, adjusts and stops charging the Tesla at home when the MANUAL car charge flag is set,
//  and logs how much energy went into the car per charging session.
//  (No automatic solar-surplus charging happens here: only the manual flag can start a charge.)
//
//  WHEN
//  ────
//  CarChargingWorker calls Do(...) in an endless loop. The CarChargingHelperState object lives in
//  the worker, so it survives between iterations (until the worker restarts).
//
//      ┌──────────────── car ready to charge? ────────────────┐
//      │ YES  → next iteration after 10 seconds               │
//      │ NO   → next iteration after 5 minutes                │
//      └──────────────────────────────────────────────────────┘
//      (the time Do(...) itself took is subtracted from that wait)
//
//  INPUTS
//  ──────
//  Car (Tessie)          : Location, IsChargePortOpen, BatteryLevel, ChargeLimit, IsCharging, ChargingAmps
//  FLAGS table           : ManualCarChargeFlag { ShouldCharge, ChargeAmps }  (set from dashboard / app)
//  Home battery (Modbus) : BatteryLevel.Level  (home battery state of charge in %)
//
//  STEP 1 — IS THE CAR READY TO CHARGE?
//  ────────────────────────────────────
//      CarIsReadyToCharge =  Location == "Thuis"
//                         && charge port is open          (cable probably plugged in)
//                         && car BatteryLevel < ChargeLimit
//
//  STEP 2 — DECISION TREE
//  ──────────────────────
//
//                              ┌──────────────────────────┐
//                              │  CarIsReadyToCharge ?    │
//                              └────────────┬─────────────┘
//                       YES ┌───────────────┴───────────────┐ NO
//                           ▼                               ▼
//      ┌──────────────────────────────────────┐   ┌────────────────────────────────────────────┐
//      │ flag.ShouldCharge                    │   │ SCENARIO D — car away / unplugged / full   │
//      │   && home battery Level > 0 % ?      │   │  • open charge session? → log energy,      │
//      └──────────┬────────────────────┬──────┘   │    close session, result = ChargingStopped │
//             YES │                    │ NO       │  • flag.ShouldCharge still on?             │
//                 ▼                    ▼          │    → reset flag to (false, 16A)            │
//   ┌───────────────────────────┐ ┌───────────┐   │  (no command is sent to the car)           │
//   │ SCENARIO A/B              │ │ car is    │   └────────────────────────────────────────────┘
//   │ amps = MIN(flag.ChargeAmps│ │ charging? │
//   │       , home battery %)   │ └──┬─────┬──┘
//   │                           │ YES│     │NO
//   │ car not charging, or      │    ▼     ▼
//   │ charging at other amps?   │  SCENARIO C   SCENARIO E
//   │  YES → log energy (start) │  log energy,  nothing to do
//   │        StartCharging(amps)│  StopCharging result = NotCharging
//   │  NO  → nothing to send    │  result =
//   │ result = ChargingManually │  ChargingStopped
//   └───────────────────────────┘
//
//  SCENARIOS
//  ─────────
//  A  Manual start       Car at home, plugged in, not full, flag ON, car NOT charging yet.
//                        → new session id (Guid v7) is created, StartCharging(amps) is sent.
//  B  Manual adjust      Same as A but the car IS charging at a different amperage
//                        (flag amps changed, or home battery % dropped below the flag amps).
//                        → energy at the OLD amps since the last measurement is logged in the
//                          same session, StartCharging(newAmps) is sent.
//                        Car already charging at the right amps → nothing is sent (steady state).
//  C  Manual stop        Car at home & ready, but flag OFF (or home battery at 0 %) while the car
//                        is still charging. → energy logged, session closed, StopCharging sent.
//                        NOTE: this also stops a charge that was started from the Tesla app.
//  D  Car not ready      Car left home, cable unplugged or ChargeLimit reached.
//                        → an open session is closed (energy logged), and the manual flag is
//                          switched off so the car won't start charging next time it comes home.
//  E  Idle               Car ready, flag OFF, car not charging → nothing happens.
//
//  AMPERAGE LIMIT (scenario A/B)
//  ─────────────────────────────
//      amps = MIN( flag.ChargeAmps , (int) home battery % )
//
//      e.g. flag = 16A, home battery 80 % → 16A
//           flag = 16A, home battery  8 % →  8A
//           flag = 16A, home battery  0 % →  not started at all (scenario C/E)
//
//      Amps → power (single phase, 230V):
//       1A =  230W   5A = 1150W   9A = 2070W   13A = 2990W
//       2A =  460W   6A = 1380W  10A = 2300W   14A = 3220W
//       3A =  690W   7A = 1610W  11A = 2530W   15A = 3450W
//       4A =  920W   8A = 1840W  12A = 2760W   16A = 3680W
//
//  ENERGY LOGGING (CAR_CHARGING_ENERGY_HISTORY)
//  ────────────────────────────────────────────
//  A row is only written on a START/CHANGE or STOP event — not on every iteration.
//
//      time ──────────────────────────────────────────────────────────────────────────►
//            start 16A              change to 10A                stop
//               │                       │                         │
//               ▼                       ▼                         ▼
//       session = new Guid     row: 16A × 230V × Δt₁        row: 10A × 230V × Δt₂
//       ts = now               ts = now                     session = null, ts = null
//               ◄──────── Δt₁ ─────────►◄────────── Δt₂ ─────────►
//
//      EnergyCharged (Wh) = ChargingAmps (as reported by the car) × 230V × Δt (hours)
//      Exceptions while writing are swallowed (charging continues, the row is lost).
//
//  RESULT (state.Result) — logged by the worker only when the Type changes
//  ───────────────────────────────────────────────────────────────────────
//      NotReadyForCharging  car not at home / unplugged / full
//      NotCharging          car ready but not charging
//      ChargingManually     manual flag active (ChargingAmps = flag amps)
//      ChargingStopped      a charge or session was just stopped
//  (GatheringSolarData, ChargingStarted, Charging and ChargingChanged, as well as
//   NumberOfSamplesToCollect / CollectedSolarPower / CollectedConsumedPower, are left over from
//   the former solar-based charging logic and are not set by the current code.)
//
// ════════════════════════════════════════════════════════════════════════════════════════════════
public interface ICarChargingHelper
{
    Task Do(CarChargingHelperState state, CancellationToken cancellationToken);
}

public class CarChargingHelper : ICarChargingHelper
{
    private readonly IFlagRepository _flagRepository;
    private readonly ICarChargingEnergyHistoryRepository _carChargingEnergyHistoryRepository;
    private readonly ICarService _carService;
    private readonly IModbusService _modbusService;

    public CarChargingHelper(
        IFlagRepository flagRepository,
        ICarChargingEnergyHistoryRepository carChargingEnergyHistoryRepository,
        ICarService carService,
        IModbusService modbusService)
    {
        _flagRepository = flagRepository;
        _carChargingEnergyHistoryRepository = carChargingEnergyHistoryRepository;
        _carService = carService;
        _modbusService = modbusService;
    }

    public async Task Do(CarChargingHelperState state, CancellationToken cancellationToken)
    {
        // Get the overview information and location from the car.
        var carOverview = await _carService.GetOverview();
        var carLocation = await _carService.GetLocation();

        // Gets the manual car charge flag
        var manualCarChargeFlag = await _flagRepository.GetManualCarChargeFlag();

        // Check if the car is parked within the "Thuis" area and the
        // charge port is open (probably connected to the house).
        state.SetCarIsReadyToCharge(carLocation.Location == "Thuis" && carOverview.IsChargePortOpen && carOverview.BatteryLevel < carOverview.ChargeLimit);

        // If this makes the car ready to charge?
        if (state.CarIsReadyToCharge)
        {
            // Get information about current solar energy.
            var batteryLevel = await _modbusService.GetBatteryLevel();

            // If the car should charge manually and the battery level is above 0%.
            if (manualCarChargeFlag.ShouldCharge && batteryLevel.Level > 0)
            {
                // Calculate the maximum current to charge the car.
                var ampsToCharge = Math.Min(manualCarChargeFlag.ChargeAmps, (int)batteryLevel.Level);

                // If the car is not charging, or the car is charging at a different current.
                if (!carOverview.IsCharging || carOverview.ChargingAmps != ampsToCharge)
                {
                    // Log the energy charged by the car on start.
                    await CalculateCarChargingEnergyOnStart(state, carOverview);

                    // Start charging the car at the maximum possible current.
                    await _carService.StartCharging(ampsToCharge);
                }

                state.SetCharging(manualCarChargeFlag);
            }
            else if (carOverview.IsCharging)
            {
                // Log the energy charged by the car on stop.
                await CalculateCarChargingEnergyOnStop(state, carOverview);

                // Stop charging the car.
                await _carService.StopCharging();
                state.StoppedCharging();
            }
        }
        else
        {
            // If the car is not ready to charge, but still has a charging session logged...
            if (state.CurrentChargeSession.HasValue)
            {
                // Log the energy charged by the car on stop.
                await CalculateCarChargingEnergyOnStop(state, carOverview);
                state.StoppedCharging();
            }

            // If the manual car charging flag is still set...
            if (manualCarChargeFlag.ShouldCharge)
            {
                // Turn off manual car charging.
                await _flagRepository.SetCarChargingFlag(false, 16);
            }
        }
    }

    private async Task CalculateCarChargingEnergyOnStart(CarChargingHelperState state, CarOverview carOverview)
    {
        if (!await CalculateCarChargingEnergy(state, carOverview))
        {
            state.CurrentChargeSession = Guid.CreateVersion7();
        }

        state.LastMeasurementTimestamp = DateTime.Now;
    }

    private async Task CalculateCarChargingEnergyOnStop(CarChargingHelperState state, CarOverview carOverview)
    {
        await CalculateCarChargingEnergy(state, carOverview);

        state.CurrentChargeSession = null;
        state.LastMeasurementTimestamp = null;
    }

    private async Task<bool> CalculateCarChargingEnergy(CarChargingHelperState state, CarOverview carOverview)
    {
        try
        {
            if (state.CurrentChargeSession.HasValue && state.LastMeasurementTimestamp.HasValue)
            {
                var timespan = DateTime.Now - state.LastMeasurementTimestamp.Value;
                var totalPower = carOverview.ChargingAmps * 230M; // Watts
                var totalEnergy = totalPower * (decimal)timespan.TotalHours; // Wh

                await _carChargingEnergyHistoryRepository.Add(new CarChargingEnergyHistoryEntry
                {
                    Id = Guid.NewGuid(),
                    Timestamp = DateTime.Now,
                    ChargingSessionId = state.CurrentChargeSession.Value,
                    ChargingAmps = carOverview.ChargingAmps,
                    ChargingDuration = timespan,
                    EnergyCharged = totalEnergy
                });

                return true;
            }
        }
        catch
        {
            // Ignore any exceptions.
        }

        return false;
    }
}

public class CarChargingHelperState
{
    public int NumberOfSamplesToCollect { get; set; }
    public bool CarIsReadyToCharge { get; set; }
    public List<decimal> CollectedSolarPower { get; private set; } = new List<decimal>();
    public List<decimal> CollectedConsumedPower { get; private set; } = new List<decimal>();
    public DateTime? LastMeasurementTimestamp { get; set; } = null;
    public Guid? CurrentChargeSession { get; set; } = null;
    public CarChargingHelperResult Result { get; set; } = new();

    internal void SetCarIsReadyToCharge(bool carIsReadyToCharge)
    {
        CarIsReadyToCharge = carIsReadyToCharge;

        Result.Type = carIsReadyToCharge ? CarChargingHelperResultType.NotCharging : CarChargingHelperResultType.NotReadyForCharging;
    }

    internal void StartedCharging(int maxPossibleCurrent, CarOverview carOverview)
    {
        Result.ChargingAmps = maxPossibleCurrent;
        Result.ChargingAmpsBefore = carOverview.ChargingAmps;
        Result.Type = carOverview.IsCharging ? CarChargingHelperResultType.ChargingChanged : CarChargingHelperResultType.ChargingStarted;
    }

    internal void SetCharging(CarOverview carOverview)
    {
        Result.ChargingAmps = Result.ChargingAmpsBefore = carOverview.ChargingAmps;
        Result.Type = carOverview.IsCharging ? CarChargingHelperResultType.Charging : CarChargingHelperResultType.NotCharging;
    }

    internal void SetCharging(ManualCarChargeFlag flag)
    {
        Result.ChargingAmps = Result.ChargingAmpsBefore = flag.ChargeAmps;
        Result.Type = flag.ShouldCharge ? CarChargingHelperResultType.ChargingManually : CarChargingHelperResultType.NotCharging;
    }

    internal void StoppedCharging()
    {
        Result.Type = CarChargingHelperResultType.ChargingStopped;
    }

    internal void GatheringData()
    {
        Result.Type = CarChargingHelperResultType.GatheringSolarData;
    }
}

public class CarChargingHelperResult
{
    public CarChargingHelperResultType Type { get; set; }
    public int ChargingAmps { get; set; }
    public int ChargingAmpsBefore { get; set; }
}

public enum CarChargingHelperResultType
{
    NotReadyForCharging,
    NotCharging,
    GatheringSolarData,
    ChargingStarted,
    Charging,
    ChargingManually,
    ChargingChanged,
    ChargingStopped
}