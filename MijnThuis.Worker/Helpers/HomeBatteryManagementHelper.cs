using Microsoft.Extensions.Caching.Memory;
using MijnThuis.DataAccess.Entities;
using MijnThuis.DataAccess.Repositories;
using MijnThuis.Integrations.Forecast;
using MijnThuis.Integrations.Solar;

namespace MijnThuis.Worker.Helpers;

// ════════════════════════════════════════════════════════════════════════════════════════════════
//  HOME BATTERY MANAGEMENT HELPER  (driven by HomeBatteryManagementWorker)
// ════════════════════════════════════════════════════════════════════════════════════════════════
//
//  PURPOSE
//  ───────
//  Lets two home batteries work together without charging each other or both chasing the grid
//  meter at the same time:
//
//      SE  = SolarEdge battery, DC coupled to the PV inverter          (max 5 kW discharge)
//      ANK = Anker SOLIX Max AC, AC coupled behind the SolarEdge meter (max 3.5 kW)
//
//  GOLDEN RULE: only ONE battery follows the grid meter (self-consumption) at any time. The other one
//  is either HELD (idle) or gets a FIXED power setpoint calculated by this helper.
//
//      SE  HOLD = remote control "charge excess PV only": cannot discharge, still stores PV excess.
//                 Refreshed every 2 min with a 10 min timeout, after which the inverter falls back
//                 to its own default mode.
//      ANK HOLD = third-party control with 0 W. The Anker battery has NO timeout: a setpoint stays
//                 active until something else is written, hence the explicit FALLBACK below.
//
//  WHEN
//  ────
//      every 15 s                       ControlBatteries        decide the mode, send the commands
//      every ITERATION_IN_MINUTES min   PrepareCheapestPeriods  rank today's & tomorrow's prices
//        (separate loop, never delays   UpdateChargingSchedule  plan cheap grid-charging periods
//         battery control)
//      control failing for 2 min        ApplyFallback           SE self-consumption + ANK HOLD
//        (then repeated every 2 min;    (a single failed read/write keeps the current commands:
//         also on worker stop)           the SE hold times out by itself)
//
//  CONFIGURATION
//  ─────────────
//      GRID_CHARGING_POWER            W    grid import while grid charging (kept below the capacity tariff)
//      MINIMUM_BATTERY_LEVEL          %    combined level the schedule keeps the batteries above (default 10)
//      ITERATION_IN_MINUTES           min  interval of the scheduling steps
//      ANKER_BATTERY_CAPACITY         Wh   usable Anker capacity (not available via Modbus); 0 = no Anker
//      ANKER_MAX_POWER                W    maximum Anker charge/discharge power        (default 3500)
//      SOLAREDGE_MAX_DISCHARGE_POWER  W    upper limit for the SolarEdge discharge power (default 5000)
//      BATTERY_BALANCE_STEP           %    max level difference while discharging and grid charging
//                                          (default 10; 0 = SE first, then ANK)
//
// ────────────────────────────────────────────────────────────────────────────────────────────────
//  STEP 1 — ControlBatteries  (every 15 s)
// ────────────────────────────────────────────────────────────────────────────────────────────────
//
//  1a. MEASUREMENTS  (W; battery power > 0 = charging, grid power > 0 = export)
//
//      house load     = solar − SE battery − grid − ANK AC power      (what the house itself uses)
//      surplus        = solar − house load                            (> 0: PV left for batteries/grid)
//      battery demand = house load − solar                            (what the batteries must supply)
//
//  1b. LATCHES  (hysteresis, so modes don't flip around a threshold)
//
//      SE full    set at SE  ≥ 99 %   cleared below 95 %
//      ANK full   set at ANK ≥ 99 %   cleared below 95 %
//      SE/ANK stalled  set when the battery being grid-charged takes < 50 % of the commanded power for
//                 3 min (BMS refuses charge below 99 %); cleared only when the grid charge request ends
//      SE empty   set at SE  ≤  2 %   cleared at   ≥ 10 %
//      ANK empty  set at ANK ≤ ANK min or DischargeablePower = 0
//                 ANK min = discharge limit configured on the Anker (read via Modbus), or its backup
//                 reserve when that is enabled and higher
//                 cleared once ANK is 8 % above the level where it was set
//                 (ignored while SE is empty as well, see 1f)
//      SE max  = min(SOLAREDGE_MAX_DISCHARGE_POWER, maximum discharge power reported by the battery)
//      ANK max = min(ANKER_MAX_POWER, DischargeablePower)
//      ANK overloaded  on  after battery demand > ANK max for 30 s           (SE takes over from ANK)
//                      off after battery demand < ANK max − 500 W for 30 s
//      PEAK            same, with SE max as threshold                        (both discharge)
//
//  1c. GRID CHARGE REQUEST
//
//      manual flag ON                 → request = GRID_CHARGING_POWER until flag.ChargeUntil
//        (flag expired → flag is switched off, no request)
//      else scheduled cheap period    → request = GRID_CHARGING_POWER until the end of that period
//        PAUSED while house load ≥ 1000 W or solar > GRID_CHARGING_POWER (capacity tariff / enough sun);
//        RESUMES once house load < 800 W, solar ≤ GRID_CHARGING_POWER − 200 W and the last pause
//        trigger is at least 1 minute ago (a kettle or a passing cloud doesn't toggle it every 15 s)
//      less than 1 minute left        → no request
//
//  1d. MODE DECISION — first matching row wins
//
//      ┌───┬───────────────────────┬──────────────────────────────────┬──────────────────────┬──────────────────────┐
//      │ # │ mode                  │ when                             │ SolarEdge            │ Anker                │
//      ├───┼───────────────────────┼──────────────────────────────────┼──────────────────────┼──────────────────────┤
//      │ 1 │ GridChargeSolarEdge   │ request && SE's turn (1h)        │ CHARGE P             │ HOLD                 │
//      │ 2 │ GridChargeAnker       │ request && ANK's turn (1h)       │ HOLD                 │ CHARGE P             │
//      │ 3 │ AllFull (+ manual off)│ request && both full/stalled     │ self-consumption     │ HOLD                 │
//      ├───┼───────────────────────┼──────────────────────────────────┼──────────────────────┼──────────────────────┤
//      │ 4 │ Peak                  │ PEAK && !SE empty                │ self-consumption     │ DISCHARGE            │
//      │   │                       │                                  │ (covers ≤ SE max)    │ demand − SE max      │
//      ├───┼───────────────────────┼──────────────────────────────────┼──────────────────────┼──────────────────────┤
//      │ 5 │ SurplusToSolarEdge    │ surplus && !SE full              │ self-consumption     │ HOLD                 │
//      │ 6 │ SurplusToAnker        │ surplus && SE full && !ANK full  │ HOLD                 │ CHARGE surplus       │
//      │ 7 │ AllFull               │ surplus && SE full && ANK full   │ self-consumption     │ HOLD                 │
//      ├───┼───────────────────────┼──────────────────────────────────┼──────────────────────┼──────────────────────┤
//      │ 8 │ AnkerSelfConsumption  │ importing && ANK's turn (1f)     │ HOLD (takes PV)      │ self-consumption     │
//      │ 9 │ SolarEdgeSelfConsump. │ everything else                  │ self-consumption     │ HOLD                 │
//      └───┴───────────────────────┴──────────────────────────────────┴──────────────────────┴──────────────────────┘
//
//      CHARGE P (grid charging): P = request power + solar − house load, so the grid import stays at
//                 the requested power whatever the house does. SE ≤ 5000 W, ANK ≤ min(ANKER_MAX_POWER,
//                 RechargeablePower). Rounded DOWN to 100 W steps, so the setpoint
//                 doesn't change with every small load change and the import never exceeds the request.
//                 P < 100 W (house uses it all) → no grid charging, rows 4–9 apply.
//      DISCHARGE (peak): a FIXED Anker setpoint = min(ANKER_MAX_POWER, DischargeablePower,
//                 battery demand − SE max), rounded to 100 W; SE self-consumption
//                 covers the rest (≤ SE max). Only SE follows the meter, so they never fight.
//      CHARGE surplus: Anker charge = surplus − SE charge (≈ export + what the Anker already takes),
//                 capped like above, rounded down to 100 W. Below 100 W → HOLD.
//      RechargeablePower / DischargeablePower: 0 = the Anker can't charge / discharge now (empty or full),
//                 unknown (register not readable) = ANKER_MAX_POWER.
//      "surplus" = surplus > 100 W, and once in a surplus mode it stays until surplus < −100 W.
//      Without a (reachable) Anker battery, rows 2, 4, 6 and 8 never match: SolarEdge-only behaviour.
//
//      Example day:
//        07:00 sun comes up, SE at 40 %        → SurplusToSolarEdge   (SE charges, ANK idle)
//        12:30 SE reaches 99 %                 → SurplusToAnker       (SE held, ANK charges the export)
//        15:00 ANK 99 %                        → AllFull              (export, or export limit if price < 0)
//        19:00 sauna on: demand 7.2 kW for 30 s→ Peak                 (SE ~5 kW + ANK fixed 2.2 kW)
//        21:00 sauna off                       → SolarEdgeSelfConsumption
//        22:00 SE 90 %, ANK 100 %              → AnkerSelfConsumption (ANK's turn, see 1f)
//        23:30 ANK drops to 80 %               → SolarEdgeSelfConsumption (SE's turn, until 70 %)
//        03:30 scheduled cheap period, SE 40 %, ANK 50 % → GridChargeSolarEdge (SE's turn, see 1h)
//        03:50 SE reaches 60 %                 → GridChargeAnker      (ANK's turn, until 70 %)
//
//  1e. EXPORT LIMITATION  (when the injection price is negative)
//
//      LIMIT export to 0 W  when price < 0 && no battery charges > 100 W && NOT(SE full && ANK not full)
//      RESET the limitation when price ≥ 0 || a battery charges > 250 W  ||    (SE full && ANK not full)
//      Needs 2 consecutive decisions and at least 10 min since the previous switch.
//      (SE full && ANK not full): the Anker battery only sees surplus as export, so a 0 W export
//      limit would curtail the PV before the Anker battery could ever store it.
//
//  1f. BALANCED DISCHARGING  (who follows the meter when importing: rows 8 and 9)
//
//      Both batteries take turns so their levels stay within BATTERY_BALANCE_STEP of each other, and both still
//      have energy left when a peak needs them together (SE alone 5 kW, ANK alone 3.5 kW, together 8.5 kW).
//
//          no turn yet           → the battery with the highest level (SE on a tie)
//          SE's turn             → ends when SE  ≤ ANK − BATTERY_BALANCE_STEP
//          ANK's turn            → ends when ANK ≤ SE  − BATTERY_BALANCE_STEP
//          ANK's turn && ANK overloaded → SE takes over while the demand is high, the turn stays with ANK
//          SE empty              → ANK, also when ANK is still latched as empty but has been able to
//                                  discharge again for 1 min (nothing else can power the house)
//          ANK empty / unavailable / BATTERY_BALANCE_STEP = 0 → SE
//
//      Example (step 10 %): SE 100 / ANK 70 → SE to 60 → ANK to 50 → SE to 40 → ANK to 30 → …
//
//  1h. BALANCED GRID CHARGING  (which battery is grid-charged: rows 1 and 2)
//
//      The mirror of 1f: only one battery is grid-charged at a time, and they take turns so their levels stay
//      within BATTERY_BALANCE_STEP of each other.
//
//          no turn yet           → the battery with the lowest level (SE on a tie)
//          SE's turn             → ends when SE  ≥ ANK + BATTERY_BALANCE_STEP
//          ANK's turn            → ends when ANK ≥ SE  + BATTERY_BALANCE_STEP
//          SE full / stalled     → ANK (unless ANK can't charge either: row 3)
//          ANK full / stalled / unavailable / RechargeablePower < 100 W → SE
//          BATTERY_BALANCE_STEP = 0 → SE first, then ANK
//          the turn is forgotten when the grid charge request ends (a pause keeps it)
//
//      Example (step 10 %): SE 30 / ANK 50 → SE to 60 → ANK to 70 → SE to 80 → ANK to 90 → SE to 99 → ANK to 99
//
//  1g. SENDING COMMANDS  (throttled, the "HOLD" side is always written first)
//
//      SolarEdge: on change (or ≥ 100 W power change), when the inverter reports another control
//                 mode than expected, or every 2 min (HOLD/CHARGE) / 15 min (self-consumption).
//      Anker:     on change (or ≥ 50 W setpoint change), when the device reports another work mode or
//                 setpoint than expected, or every 2 min.
//      Anker unreachable: the rules continue SolarEdge-only, and HOLD (0 W) keeps being attempted every
//                 2 min, so an Anker that comes back in self-consumption never follows the meter together
//                 with the SolarEdge battery.
//      Self-check: a fixed Anker setpoint and the actual Anker power with opposite signs is logged once as
//                 a warning (the whole rule set relies on Active Power > 0 meaning discharging).
//
// ────────────────────────────────────────────────────────────────────────────────────────────────
//  STEP 2 — PrepareCheapestPeriods  (for TODAY and TOMORROW)
// ────────────────────────────────────────────────────────────────────────────────────────────────
//
//      DAY_AHEAD_ENERGY_PRICES (date) ──sort by price, then time, number 1..N──► DAY_AHEAD_CHEAPEST_ENERGY_PRICES
//      Only periods whose From is not present yet are inserted; existing rows (and ShouldCharge) stay.
//      No prices for that date yet → nothing happens.
//
// ────────────────────────────────────────────────────────────────────────────────────────────────
//  STEP 3 — UpdateChargingSchedule  (plans which periods get ShouldCharge = true)
// ────────────────────────────────────────────────────────────────────────────────────────────────
//
//  Both batteries are simulated as ONE battery:
//      capacity = SE max energy + ANKER_BATTERY_CAPACITY
//      level    = (SE energy + ANK energy) ÷ capacity
//
//  Quarter-hour by quarter-hour from now until the end of tomorrow (consumption profile corrected for
//  Anker charging/discharging, see ANKER_ENERGY_HISTORY):
//
//      level(t) = clamp( level(t−1) + (solar − consumption + grid charging) ÷ capacity × 100 , 0, 100 )
//      grid charging = GRID_CHARGING_POWER ÷ 4 Wh in periods that are already scheduled
//
//  LOWEST/HIGHEST level are tracked where prices are known, then at most one change per rule:
//
//      A  LOWEST < MIN                       → SCHEDULE the cheapest unscheduled period before LOWEST
//      B  LOWEST ≥ MIN + one period %        → UNSCHEDULE the most expensive scheduled period before LOWEST
//         MIN ≤ LOWEST < MIN + one period %  → dead band, nothing changes
//      C  HIGHEST ≥ 99 %                     → UNSCHEDULE the most expensive scheduled period before HIGHEST
//
//      one period % = GRID_CHARGING_POWER ÷ 4 ÷ capacity × 100
//
// ════════════════════════════════════════════════════════════════════════════════════════════════
public interface IHomeBatteryManagementHelper
{
    Task ControlBatteries(HomeBatteryManagementState state, CancellationToken cancellationToken);
    Task ApplyFallback(HomeBatteryManagementState state);
    Task PrepareCheapestPeriods(CancellationToken cancellationToken);
    Task UpdateChargingSchedule(CancellationToken cancellationToken);
}

public class HomeBatteryManagementHelper : IHomeBatteryManagementHelper
{
    private const int DefaultMinimumBatteryLevel = 10;
    private static readonly TimeSpan SolarEdgeHoldDuration = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ActiveCommandRefreshInterval = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan SelfConsumptionRefreshInterval = TimeSpan.FromMinutes(15);

    private readonly IForecastService _forecastService;
    private readonly IModbusService _modbusService;
    private readonly IAnkerModbusService _ankerModbusService;
    private readonly IConfiguration _configuration;
    private readonly IMemoryCache _memoryCache;
    private readonly IDayAheadEnergyPricesRepository _dayAheadEnergyPricesRepository;
    private readonly ISolarPowerHistoryRepository _solarPowerHistoryRepository;
    private readonly IEnergyForecastsRepository _energyForecastsRepository;
    private readonly IFlagRepository _flagRepository;
    private readonly ILogger<HomeBatteryManagementHelper> _logger;

    public HomeBatteryManagementHelper(
        IForecastService forecastService,
        IModbusService modbusService,
        IAnkerModbusService ankerModbusService,
        IConfiguration configuration,
        IMemoryCache memoryCache,
        IDayAheadEnergyPricesRepository dayAheadEnergyPricesRepository,
        ISolarPowerHistoryRepository solarPowerHistoryRepository,
        IEnergyForecastsRepository energyForecastsRepository,
        IFlagRepository flagRepository,
        ILogger<HomeBatteryManagementHelper> logger)
    {
        _forecastService = forecastService;
        _modbusService = modbusService;
        _ankerModbusService = ankerModbusService;
        _configuration = configuration;
        _memoryCache = memoryCache;
        _dayAheadEnergyPricesRepository = dayAheadEnergyPricesRepository;
        _solarPowerHistoryRepository = solarPowerHistoryRepository;
        _energyForecastsRepository = energyForecastsRepository;
        _flagRepository = flagRepository;
        _logger = logger;
    }

    private int AnkerCapacity => _configuration.GetValue("ANKER_BATTERY_CAPACITY", 0);

    private HomeBatteryManagementSettings Settings => new()
    {
        GridChargingPower = _configuration.GetValue<int>("GRID_CHARGING_POWER"),
        AnkerMaximumPower = _configuration.GetValue("ANKER_MAX_POWER", 3500),
        SolarEdgeMaximumDischargePower = _configuration.GetValue("SOLAREDGE_MAX_DISCHARGE_POWER", 5000),
        BalanceStep = _configuration.GetValue("BATTERY_BALANCE_STEP", 10)
    };

    public async Task ControlBatteries(HomeBatteryManagementState state, CancellationToken cancellationToken)
    {
        var now = DateTime.Now;
        var settings = Settings;

        var solarEdge = await _modbusService.GetBulkOverview();
        var anker = await TryGetAnkerOverview();
        var gridChargeRequest = await GetGridChargeRequest(now, settings);
        var energyPrice = await _dayAheadEnergyPricesRepository.GetEnergyPriceForTimestamp(now);

        var input = new HomeBatteryManagementInput
        {
            Now = now,
            SolarPower = solarEdge.CurrentSolarPower,
            SolarEdgeBatteryPower = solarEdge.CurrentBatteryPower,
            GridPower = solarEdge.CurrentGridPower,
            SolarEdgeLevel = solarEdge.BatteryLevel,
            SolarEdgeDischargeablePower = solarEdge.BatteryMaxDischargePower,
            AnkerAvailable = anker is not null,
            AnkerAcPower = anker is not null ? -anker.CurrentActivePower : 0M,
            AnkerLevel = anker?.BatteryLevel ?? 0M,
            AnkerMinimumLevel = GetAnkerMinimumLevel(anker),
            AnkerRechargeablePower = anker?.RechargeablePower,
            AnkerDischargeablePower = anker?.DischargeablePower,
            GridChargeRequest = gridChargeRequest,
            InjectionPrice = energyPrice.InjectionCentsPerKWh,
            HasExportLimitation = solarEdge.HasExportLimitation
        };

        var previousMode = state.LastMode;
        var decision = HomeBatteryManagementRules.Decide(input, state, settings);

        if (decision.Mode != previousMode)
        {
            _logger.LogInformation(
                "Home battery mode {PreviousMode} → {Mode} (house {HouseLoad}W, solar {Solar}W, grid {Grid}W, SE {SolarEdgeLevel}%, ANK {AnkerLevel}%): SolarEdge {SolarEdgeCommand}, Anker {AnkerCommand}",
                previousMode, decision.Mode, Math.Round(input.HouseLoad), Math.Round(input.SolarPower), Math.Round(input.GridPower),
                Math.Round(input.SolarEdgeLevel), Math.Round(input.AnkerLevel), decision.SolarEdge, decision.Anker);
        }

        if (decision.StopManualCharging)
        {
            _logger.LogInformation("Both home batteries are full: stopping manual grid charging");
            await _flagRepository.SetManualHomeBatteryChargeFlag(false, 0, DateTime.MinValue);
        }

        // Release the battery that has to stop first, so both never follow the grid meter at the same time.
        if (decision.SolarEdge.Type == SolarEdgeCommandType.Hold)
        {
            await ApplySolarEdgeCommand(decision.SolarEdge, solarEdge, state, now);
            await ApplyAnkerCommand(decision.Anker, anker, state, now);
        }
        else
        {
            await ApplyAnkerCommand(decision.Anker, anker, state, now);
            await ApplySolarEdgeCommand(decision.SolarEdge, solarEdge, state, now);
        }

        await ApplyExportLimitation(decision.LimitExport, input);
    }

    public async Task ApplyFallback(HomeBatteryManagementState state)
    {
        _logger.LogWarning("Applying home battery fallback: SolarEdge self-consumption, Anker on hold");

        try
        {
            await _modbusService.StopChargingBattery();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Home battery fallback could not switch the SolarEdge battery to self-consumption");
        }

        if (AnkerCapacity > 0)
        {
            try
            {
                await _ankerModbusService.SetActivePower(0);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Home battery fallback could not put the Anker battery on hold");
            }
        }

        state.LastMode = null;
        state.LastSolarEdgeCommand = null;
        state.LastAnkerCommand = null;
    }

    // The backup reserve only counts when it is switched on; the highest of both limits stops the battery first.
    private static decimal GetAnkerMinimumLevel(AnkerModbusDataSet? anker)
    {
        if (anker is null)
        {
            return 0M;
        }

        return anker.IsBackupReserveEnabled ? Math.Max(anker.DischargeLimitSoc, anker.ReserveSoc) : anker.DischargeLimitSoc;
    }

    private async Task<AnkerModbusDataSet?> TryGetAnkerOverview()
    {
        if (AnkerCapacity <= 0)
        {
            return null;
        }

        try
        {
            return await _ankerModbusService.GetBulkOverview();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Anker battery is not reachable, continuing with the SolarEdge battery only");
            return null;
        }
    }

    private async Task<GridChargeRequest?> GetGridChargeRequest(DateTime now, HomeBatteryManagementSettings settings)
    {
        var manualChargingFlag = await _flagRepository.GetManualHomeBatteryChargeFlag();
        if (manualChargingFlag.ShouldCharge)
        {
            if (manualChargingFlag.ChargeUntil > now)
            {
                // GRID_CHARGING_POWER is the capacity tariff limit, so it applies to manual charging as well.
                return new GridChargeRequest(true, settings.GridChargingPower, manualChargingFlag.ChargeUntil);
            }

            _logger.LogInformation("Manual home battery charging expired at {ChargeUntil}", manualChargingFlag.ChargeUntil);
            await _flagRepository.SetManualHomeBatteryChargeFlag(false, 0, DateTime.MinValue);
        }

        var currentPeriod = await _dayAheadEnergyPricesRepository.GetCheapestEnergyPriceForTimestamp(now);
        if (currentPeriod.To > now && currentPeriod.ShouldCharge)
        {
            return new GridChargeRequest(false, settings.GridChargingPower, currentPeriod.To);
        }

        return null;
    }

    private async Task ApplySolarEdgeCommand(SolarEdgeCommand command, ModbusDataSet current, HomeBatteryManagementState state, DateTime now)
    {
        var last = state.LastSolarEdgeCommand;
        var changed = last is null || last.Type != command.Type || Math.Abs(last.Power - command.Power) >= 100;
        var expectedControlMode = command.Type == SolarEdgeCommandType.SelfConsumption ? StorageControlMode.MaximizeSelfConsumption : StorageControlMode.RemoteControl;
        var mismatch = current.StorageControlMode != expectedControlMode;
        var refreshInterval = command.Type == SolarEdgeCommandType.SelfConsumption ? SelfConsumptionRefreshInterval : ActiveCommandRefreshInterval;
        var due = now - state.LastSolarEdgeCommandSent >= refreshInterval;

        if (!changed && !mismatch && !due)
        {
            return;
        }

        switch (command.Type)
        {
            case SolarEdgeCommandType.SelfConsumption:
                await _modbusService.StopChargingBattery();
                break;
            case SolarEdgeCommandType.Hold:
                await _modbusService.HoldBattery(SolarEdgeHoldDuration);
                break;
            case SolarEdgeCommandType.Charge:
                await _modbusService.StartChargingBattery(command.Duration, command.Power);
                break;
        }

        state.LastSolarEdgeCommand = command;
        state.LastSolarEdgeCommandSent = now;
    }

    private async Task ApplyAnkerCommand(AnkerCommand command, AnkerModbusDataSet? current, HomeBatteryManagementState state, DateTime now)
    {
        if (current is null)
        {
            await TryHoldUnreachableAnker(state, now);
            return;
        }

        CheckAnkerSignConvention(current, state);

        var last = state.LastAnkerCommand;
        var changed = last is null || last.Type != command.Type || Math.Abs(last.Power - command.Power) >= 50;
        var mismatch = command.Type == AnkerCommandType.SelfConsumption
            ? current.WorkMode != AnkerWorkMode.SelfConsumption
            : current.WorkMode != AnkerWorkMode.ThirdPartyControl || Math.Abs(current.ActivePowerControl - command.Power) >= 50;
        var due = now - state.LastAnkerCommandSent >= ActiveCommandRefreshInterval;

        if (!changed && !mismatch && !due)
        {
            return;
        }

        if (command.Type == AnkerCommandType.SelfConsumption)
        {
            await _ankerModbusService.SetSelfConsumption();
        }
        else
        {
            await _ankerModbusService.SetActivePower(command.Power);
        }

        state.LastAnkerCommand = command;
        state.LastAnkerCommandSent = now;
    }

    // An Anker battery that drops off the network keeps its last work mode or setpoint, and the rules now let the
    // SolarEdge battery follow the grid meter. Keep trying to put the Anker on hold so both never follow the meter.
    private async Task TryHoldUnreachableAnker(HomeBatteryManagementState state, DateTime now)
    {
        if (AnkerCapacity <= 0)
        {
            return;
        }

        var isHeld = state.LastAnkerCommand == AnkerCommand.Hold;
        var due = now - state.LastAnkerCommandSent >= ActiveCommandRefreshInterval;
        if (isHeld && !due)
        {
            return;
        }

        state.LastAnkerCommandSent = now;

        try
        {
            await _ankerModbusService.SetActivePower(0);
            state.LastAnkerCommand = AnkerCommand.Hold;
        }
        catch (Exception ex)
        {
            state.LastAnkerCommand = null;
            _logger.LogWarning(ex, "Could not put the unreachable Anker battery on hold");
        }
    }

    // Everything depends on ActivePowerW > 0 meaning "discharging". When a fixed setpoint is active, the actual
    // power must have the same sign; if not, the sign convention is inverted somewhere and the rules are unreliable.
    private void CheckAnkerSignConvention(AnkerModbusDataSet current, HomeBatteryManagementState state)
    {
        var hasSetpoint = current.WorkMode == AnkerWorkMode.ThirdPartyControl && Math.Abs(current.ActivePowerControl) >= 500;
        var signMismatch = hasSetpoint && Math.Abs(current.CurrentActivePower) >= 200
            && Math.Sign(current.CurrentActivePower) != Math.Sign(current.ActivePowerControl);

        if (signMismatch && !state.AnkerSignMismatchLogged)
        {
            _logger.LogWarning(
                "Anker battery power {ActivePower}W has the opposite sign of its setpoint {Setpoint}W: check the sign convention of the Anker Modbus registers",
                current.CurrentActivePower, current.ActivePowerControl);
        }

        if (hasSetpoint)
        {
            state.AnkerSignMismatchLogged = signMismatch;
        }
    }

    private async Task ApplyExportLimitation(bool? limitExport, HomeBatteryManagementInput input)
    {
        if (limitExport == true)
        {
            _logger.LogInformation("Stop exporting energy: injection price is {InjectionPrice} and no battery can store the surplus", input.InjectionPrice);
            await _modbusService.SetExportLimitation(0);
        }
        else if (limitExport == false)
        {
            _logger.LogInformation("Start exporting energy: injection price is {InjectionPrice} or a battery can store the surplus", input.InjectionPrice);
            await _modbusService.ResetExportLimitation();
        }
    }

    public async Task UpdateChargingSchedule(CancellationToken cancellationToken)
    {
        var gridChargingPower = _configuration.GetValue<int>("GRID_CHARGING_POWER");
        var minimumBatteryLevel = _configuration.GetValue("MINIMUM_BATTERY_LEVEL", DefaultMinimumBatteryLevel);

        // Gets the solar forecast.
        var solarForecast = await GetSolarForecast();

        // Both batteries are simulated as one battery.
        var (currentBatteryLevel, maximumBatteryEnergy) = await GetCombinedBatteryLevel();
        if (maximumBatteryEnergy <= 0)
        {
            _logger.LogWarning("No battery capacity available; keeping the current charging schedule");
            return;
        }

        var now = DateTime.Now.TimeOfDay;

        // Estimate when battery will be empty based on historic consumption.
        var averageEnergyConsumption = await _solarPowerHistoryRepository.GetAverageEnergyConsumption(DateTime.Today, cancellationToken);
        if (averageEnergyConsumption.Count == 0)
        {
            _logger.LogWarning("No energy consumption history available; keeping the current charging schedule");
            return;
        }

        ReorderAverageEnergyConsumption(averageEnergyConsumption, now);
        var cumulativeBatteryLevel = currentBatteryLevel;
        var currentDateTime = DateTime.Today;
        var lowestBatteryLevel = (BatteryLevel: (int)Math.Round(cumulativeBatteryLevel), Timestamp: DateTime.MaxValue);
        var highestBatteryLevel = (BatteryLevel: (int)Math.Round(cumulativeBatteryLevel), Timestamp: DateTime.MinValue);
        for (int i = 0; i < averageEnergyConsumption.Count; i++)
        {
            var timeOfDay = averageEnergyConsumption[i].TimeOfDay;

            var dateTime = timeOfDay >= now ? DateTime.Today.Add(timeOfDay) : DateTime.Today.AddDays(1).Add(timeOfDay);
            currentDateTime = dateTime > currentDateTime ? dateTime : DateTime.Today.AddDays(1).Add(timeOfDay);

            var forecastedSolarEnergy = FindForecastedSolarEnergy(solarForecast, currentDateTime);

            var consumption = averageEnergyConsumption[i].Consumption;
            var energyToBattery = forecastedSolarEnergy - consumption;

            // Periods that are already scheduled add the grid charging energy.
            var cheapestEnergyPriceEntry = await _dayAheadEnergyPricesRepository.GetCheapestEnergyPriceForTimestamp(currentDateTime);
            if (cheapestEnergyPriceEntry.ShouldCharge)
            {
                energyToBattery = (int)Math.Round(gridChargingPower / 4M) - consumption + forecastedSolarEnergy;
            }

            cumulativeBatteryLevel += energyToBattery / maximumBatteryEnergy * 100M;
            cumulativeBatteryLevel = Math.Clamp(cumulativeBatteryLevel, 0, 100);

            var estimatedBatteryLevel = (int)Math.Round(cumulativeBatteryLevel);
            if (lowestBatteryLevel.Timestamp == DateTime.MaxValue || (estimatedBatteryLevel < lowestBatteryLevel.BatteryLevel && cheapestEnergyPriceEntry.EuroPerMWh.HasValue))
            {
                lowestBatteryLevel = (estimatedBatteryLevel, currentDateTime);
            }

            if (estimatedBatteryLevel > highestBatteryLevel.BatteryLevel && cheapestEnergyPriceEntry.EuroPerMWh.HasValue)
            {
                highestBatteryLevel = (estimatedBatteryLevel, currentDateTime);
            }

            await _energyForecastsRepository.SaveEnergyForecast(new EnergyForecastEntry
            {
                Date = currentDateTime,
                EnergyConsumptionInWattHours = consumption,
                SolarEnergyInWattHours = forecastedSolarEnergy,
                EstimatedBatteryLevel = estimatedBatteryLevel
            });
        }

        // One grid-charging period (15 minutes) adds this many percent to the batteries.
        var chargingPeriodPercentage = gridChargingPower / 4M / maximumBatteryEnergy * 100M;

        if (lowestBatteryLevel.BatteryLevel < minimumBatteryLevel)
        {
            // Batteries would drop below the minimum: schedule the cheapest unscheduled period before that moment.
            var cheapestEnergyPrice = await _dayAheadEnergyPricesRepository.GetCheapestEnergyPriceUpToTimestamp(lowestBatteryLevel.Timestamp);
            if (cheapestEnergyPrice != null)
            {
                _logger.LogInformation("Estimated battery level drops to {Level}% at {Timestamp}; scheduling grid charging between {From} and {To}", lowestBatteryLevel.BatteryLevel, lowestBatteryLevel.Timestamp, cheapestEnergyPrice.From, cheapestEnergyPrice.To);
                await _dayAheadEnergyPricesRepository.SetEnergyPriceShouldCharge(cheapestEnergyPrice.Id, true);
            }
            else
            {
                _logger.LogWarning("Estimated battery level drops to {Level}% at {Timestamp}, but no cheapest energy price period is available to schedule", lowestBatteryLevel.BatteryLevel, lowestBatteryLevel.Timestamp);
            }
        }
        else if (lowestBatteryLevel.BatteryLevel >= minimumBatteryLevel + chargingPeriodPercentage)
        {
            // More than one charging period of headroom above the minimum: drop the most expensive scheduled
            // period. Removing one at a time (instead of clearing everything) keeps the schedule stable.
            var mostExpensiveEnergyPrice = await _dayAheadEnergyPricesRepository.GetMostExpensiveEnergyPriceUpToTimestamp(lowestBatteryLevel.Timestamp);
            if (mostExpensiveEnergyPrice != null)
            {
                _logger.LogInformation("Estimated battery level stays above {Level}%; unscheduling grid charging between {From} and {To}", lowestBatteryLevel.BatteryLevel, mostExpensiveEnergyPrice.From, mostExpensiveEnergyPrice.To);
                await _dayAheadEnergyPricesRepository.SetEnergyPriceShouldCharge(mostExpensiveEnergyPrice.Id, false);
            }
        }

        if (highestBatteryLevel.BatteryLevel >= 99)
        {
            var mostExpensiveEnergyPrice = await _dayAheadEnergyPricesRepository.GetMostExpensiveEnergyPriceUpToTimestamp(highestBatteryLevel.Timestamp);
            if (mostExpensiveEnergyPrice != null)
            {
                await _dayAheadEnergyPricesRepository.SetEnergyPriceShouldCharge(mostExpensiveEnergyPrice.Id, false);
            }
        }
    }

    private async Task<(decimal Level, decimal MaximumEnergy)> GetCombinedBatteryLevel()
    {
        var solarEdge = await _modbusService.GetBatteryLevel();
        var solarEdgeEnergy = solarEdge.Level / 100M * solarEdge.MaxEnergy;
        var maximumEnergy = solarEdge.MaxEnergy;
        var energy = solarEdgeEnergy;

        if (AnkerCapacity > 0)
        {
            try
            {
                var anker = await _ankerModbusService.GetBatteryLevel();
                maximumEnergy += AnkerCapacity;
                energy += anker.Level / 100M * AnkerCapacity;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Anker battery level is not available; scheduling with the SolarEdge battery only");
            }
        }

        return maximumEnergy > 0 ? (energy / maximumEnergy * 100M, maximumEnergy) : (0M, 0M);
    }

    private static int FindForecastedSolarEnergy(ForecastOverview solarForecast, DateTime dateTime)
    {
        // Normalize to the nearest 30-minute interval.
        dateTime = dateTime.Minute == 0 || dateTime.Minute == 15
            ? new DateTime(dateTime.Year, dateTime.Month, dateTime.Day, dateTime.Hour, 0, 0)
            : new DateTime(dateTime.Year, dateTime.Month, dateTime.Day, dateTime.Hour, 30, 0);

        var period = solarForecast.WattHourPeriods.FirstOrDefault(x => x.Timestamp == dateTime);

        // Each period represents 30 minutes, so we take half of the watt hours for 15 minutes.
        return period != null ? (int)Math.Round(period.WattHours / 2M) : 0;
    }

    // Rotates the profile so it starts at the current time and covers the rest of today and all of tomorrow.
    private static void ReorderAverageEnergyConsumption(List<ConsumptionPerFifteenMinutes> averageEnergyConsumption, TimeSpan now)
    {
        var splitIndex = averageEnergyConsumption.FindIndex(x => x.TimeOfDay >= now);
        if (splitIndex == -1)
        {
            return;
        }

        var entriesBeforeNow = averageEnergyConsumption.Take(splitIndex).ToList();
        var entriesFromNow = averageEnergyConsumption.Skip(splitIndex).ToList();

        averageEnergyConsumption.Clear();
        averageEnergyConsumption.AddRange(entriesFromNow);
        averageEnergyConsumption.AddRange(entriesBeforeNow);
        averageEnergyConsumption.AddRange(entriesFromNow);
    }

    public async Task PrepareCheapestPeriods(CancellationToken cancellationToken)
    {
        var today = DateTime.Today;

        await PrepareCheapestPeriodsForDate(today, cancellationToken);
        await PrepareCheapestPeriodsForDate(today.AddDays(1), cancellationToken);
    }

    // Adds any price periods that are not yet present in the cheapest-periods table. A previous run may
    // have been interrupted halfway, so only checking whether any entry exists would leave gaps forever.
    private async Task PrepareCheapestPeriodsForDate(DateTime date, CancellationToken cancellationToken)
    {
        var prices = await _dayAheadEnergyPricesRepository.GetEnergyPriceForDate(date, cancellationToken);
        if (prices.Count == 0)
        {
            return;
        }

        var existingPeriods = await _dayAheadEnergyPricesRepository.GetCheapestEnergyPriceForDate(date, cancellationToken);
        var existingFrom = existingPeriods.Select(x => x.From).ToHashSet();

        var order = 0;
        var missingPeriods = prices
            .OrderBy(x => x.EuroPerMWh)
            .ThenBy(x => x.From)
            .Select(price => new DayAheadCheapestEnergyPricesEntry
            {
                From = price.From,
                To = price.To,
                Order = ++order,
                EuroPerMWh = price.EuroPerMWh
            })
            .Where(x => !existingFrom.Contains(x.From))
            .ToList();

        if (missingPeriods.Count == 0)
        {
            return;
        }

        _logger.LogInformation("Adding {Count} missing cheapest energy price periods for {Date}", missingPeriods.Count, date);
        await _dayAheadEnergyPricesRepository.AddCheapestEnergyPrices(missingPeriods, cancellationToken);
    }

    private async Task<ForecastOverview> GetSolarForecast()
    {
        var forecastCacheKey = "Cached-SolarForecastOverview";
        if (_memoryCache.TryGetValue(forecastCacheKey, out ForecastOverview? cachedForecast) && cachedForecast is not null)
        {
            return cachedForecast;
        }

        const decimal LATITUDE = 51.06M;
        const decimal LONGITUDE = 4.36M;
        const byte DAMPING = 1;

        // Gets the solar forecast estimates for today and for each solar orientation plane.
        // 6 panels facing ZW, 3 panels facing NO, and 4 panels facing ZO.
        var zw6 = await _forecastService.GetSolarForecastEstimate(LATITUDE, LONGITUDE, 39M, 43M, 2.4M, DAMPING);
        var no3 = await _forecastService.GetSolarForecastEstimate(LATITUDE, LONGITUDE, 39M, -137M, 1.2M, DAMPING);
        var zo4 = await _forecastService.GetSolarForecastEstimate(LATITUDE, LONGITUDE, 10M, -47M, 1.6M, DAMPING);

        var result = new ForecastOverview
        {
            EstimatedWattHoursToday = zw6.EstimatedWattHoursToday + no3.EstimatedWattHoursToday + zo4.EstimatedWattHoursToday,
            EstimatedWattHoursTomorrow = zw6.EstimatedWattHoursTomorrow + no3.EstimatedWattHoursTomorrow + zo4.EstimatedWattHoursTomorrow,
            Sunrise = zw6.Sunrise,
            Sunset = zw6.Sunset,
            WattHourPeriods = BuildPeriods(zw6.WattHourPeriods, no3.WattHourPeriods, zo4.WattHourPeriods)
        };

        _memoryCache.Set(forecastCacheKey, result, TimeSpan.FromMinutes(30));
        return result;
    }

    private static List<WattHourPeriod> BuildPeriods(List<WattHourPeriod> wattHourPeriods1, List<WattHourPeriod> wattHourPeriods2, List<WattHourPeriod> wattHourPeriods3)
    {
        var result = new List<WattHourPeriod>();

        for (var i = 0; i < wattHourPeriods1.Count; i++)
        {
            result.Add(new WattHourPeriod
            {
                Timestamp = wattHourPeriods1[i].Timestamp,
                WattHours = wattHourPeriods1[i].WattHours + wattHourPeriods2[i].WattHours + wattHourPeriods3[i].WattHours
            });
        }

        return result;
    }
}
