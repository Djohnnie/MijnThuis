namespace MijnThuis.Worker.Helpers;

// Pure decision logic for HomeBatteryManagementHelper: no I/O, so every scenario can be tested in isolation.
// The full rule set is documented at the top of HomeBatteryManagementHelper.cs.
public static class HomeBatteryManagementRules
{
    public const decimal FullLevel = 99M;
    public const decimal NotFullAnymoreLevel = 95M;
    public const decimal EmptyLevel = 2M;
    public const decimal NotEmptyAnymoreLevel = 10M;
    public const decimal AnkerNotEmptyAnymoreMargin = 8M;
    public const decimal MinimumPower = 100M;
    public const decimal SurplusThreshold = 100M;
    public const decimal PeakHysteresis = 500M;
    public const decimal ScheduledChargingMaximumHouseLoad = 1000M;
    public const decimal ScheduledChargingResumeHouseLoad = 800M;
    public const decimal ScheduledChargingResumeSolarMargin = 200M;
    public const decimal SolarEdgePowerStep = 100M;
    public const decimal AnkerPowerStep = 100M;
    public const decimal SolarEdgeMaximumChargePower = 5000M;
    public const decimal ExportLimitBatteryIdlePower = 100M;
    public const decimal ExportLimitBatteryChargingPower = 250M;
    public const int ExportLimitRequiredConsecutiveDecisions = 2;
    public static readonly TimeSpan PeakConfirmationDuration = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan AnkerEmptyRetryDelay = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan StalledChargingDuration = TimeSpan.FromMinutes(3);
    public static readonly TimeSpan ScheduledChargingMinimumPause = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan MinimumChargingDuration = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan MaximumChargingDuration = TimeSpan.FromHours(8);
    public static readonly TimeSpan ExportLimitMinimumSwitchInterval = TimeSpan.FromMinutes(10);

    public static HomeBatteryManagementDecision Decide(HomeBatteryManagementInput input, HomeBatteryManagementState state, HomeBatteryManagementSettings settings)
    {
        UpdateLevelLatches(input, state);
        var solarEdgeMaximumDischargePower = input.SolarEdgeMaximumDischargePower(settings);
        state.Peak.Update(input.Now, input.BatteryDemand, solarEdgeMaximumDischargePower, solarEdgeMaximumDischargePower - PeakHysteresis);

        var ankerMaximumDischargePower = input.AnkerMaximumDischargePower(settings);
        state.AnkerOverloaded.Update(input.Now, input.BatteryDemand, ankerMaximumDischargePower, ankerMaximumDischargePower - PeakHysteresis);

        var decision = DecideGridCharging(input, state, settings)
            ?? DecidePeak(input, state, settings)
            ?? DecideSurplus(input, state, settings)
            ?? DecideImport(input, state, settings);

        decision.LimitExport = DecideExportLimitation(input, state);
        state.LastMode = decision.Mode;

        return decision;
    }

    private static void UpdateLevelLatches(HomeBatteryManagementInput input, HomeBatteryManagementState state)
    {
        if (input.SolarEdgeLevel >= FullLevel) state.SolarEdgeFull = true;
        else if (input.SolarEdgeLevel < NotFullAnymoreLevel) state.SolarEdgeFull = false;

        if (input.AnkerLevel >= FullLevel) state.AnkerFull = true;
        else if (input.AnkerLevel < NotFullAnymoreLevel) state.AnkerFull = false;

        if (input.SolarEdgeLevel <= EmptyLevel) state.SolarEdgeEmpty = true;
        else if (input.SolarEdgeLevel >= NotEmptyAnymoreLevel) state.SolarEdgeEmpty = false;

        // The Anker battery stops at the minimum level configured on the device, or earlier when it reports that it can't discharge.
        if (input.AnkerAvailable)
        {
            if (input.AnkerDischargeablePower == 0 || input.AnkerLevel <= input.AnkerMinimumLevel)
            {
                state.AnkerEmpty = true;
                state.AnkerEmptyAtLevel = input.AnkerLevel;
                state.AnkerLastSeenEmpty = input.Now;
            }
            else if (input.AnkerLevel >= state.AnkerEmptyAtLevel + AnkerNotEmptyAnymoreMargin)
            {
                state.AnkerEmpty = false;
            }
        }
    }

    private static HomeBatteryManagementDecision? DecideGridCharging(HomeBatteryManagementInput input, HomeBatteryManagementState state, HomeBatteryManagementSettings settings)
    {
        var request = input.GridChargeRequest;
        if (request is null || request.Until - input.Now < MinimumChargingDuration)
        {
            EndGridCharging(state);
            return null;
        }

        if (!request.IsManual && IsScheduledChargingPaused(input, state, settings))
        {
            ResetStalledDetection(state);
            return null;
        }

        DetectStalledCharging(input, state);

        // Keep the grid import at the requested power: solar covers the house first, the rest goes to the battery.
        // Rounding down keeps the setpoint stable while the house load wanders and never imports more than requested.
        var chargePower = request.Power + input.SolarPower - input.HouseLoad;
        var timeRemaining = request.Until - input.Now;
        var duration = timeRemaining > MaximumChargingDuration ? MaximumChargingDuration : timeRemaining;

        var chargingBattery = DecideChargingBattery(input, state, settings);

        if (chargingBattery == HomeBattery.SolarEdge)
        {
            chargePower = RoundDown(Math.Min(chargePower, SolarEdgeMaximumChargePower), SolarEdgePowerStep);
            if (chargePower < MinimumPower)
            {
                return null;
            }

            state.LastGridChargePower = chargePower;

            return new HomeBatteryManagementDecision
            {
                Mode = HomeBatteryManagementMode.GridChargeSolarEdge,
                SolarEdge = SolarEdgeCommand.Charge((int)chargePower, duration),
                Anker = AnkerCommand.Hold
            };
        }

        if (chargingBattery == HomeBattery.Anker)
        {
            chargePower = RoundDown(Math.Min(chargePower, input.AnkerMaximumChargePower(settings)), AnkerPowerStep);
            if (chargePower < MinimumPower)
            {
                return null;
            }

            state.LastGridChargePower = chargePower;

            return new HomeBatteryManagementDecision
            {
                Mode = HomeBatteryManagementMode.GridChargeAnker,
                SolarEdge = SolarEdgeCommand.Hold,
                Anker = AnkerCommand.Setpoint(-(int)chargePower)
            };
        }

        ResetStalledDetection(state);

        return new HomeBatteryManagementDecision
        {
            Mode = HomeBatteryManagementMode.AllFull,
            SolarEdge = SolarEdgeCommand.SelfConsumption,
            Anker = AnkerCommand.Hold,
            StopManualCharging = request.IsManual
        };
    }

    // Mirror of balanced discharging: only one battery is grid-charged at a time, and they take turns so their levels
    // stay within BalanceStep of each other. The leader charges until it is BalanceStep above the other battery.
    private static HomeBattery? DecideChargingBattery(HomeBatteryManagementInput input, HomeBatteryManagementState state, HomeBatteryManagementSettings settings)
    {
        var solarEdgeCanCharge = !state.SolarEdgeFull && !state.SolarEdgeStalled;
        var ankerCanCharge = input.AnkerAvailable && !state.AnkerFull && !state.AnkerStalled
            && input.AnkerMaximumChargePower(settings) >= MinimumPower;

        if (!solarEdgeCanCharge || !ankerCanCharge || settings.BalanceStep <= 0)
        {
            return solarEdgeCanCharge ? HomeBattery.SolarEdge : ankerCanCharge ? HomeBattery.Anker : null;
        }

        var leader = state.ChargeLeader ?? (input.AnkerLevel < input.SolarEdgeLevel ? HomeBattery.Anker : HomeBattery.SolarEdge);

        if (leader == HomeBattery.SolarEdge && input.SolarEdgeLevel >= input.AnkerLevel + settings.BalanceStep)
        {
            leader = HomeBattery.Anker;
        }
        else if (leader == HomeBattery.Anker && input.AnkerLevel >= input.SolarEdgeLevel + settings.BalanceStep)
        {
            leader = HomeBattery.SolarEdge;
        }

        state.ChargeLeader = leader;

        return leader;
    }

    // Scheduled grid charging pauses while the house uses a lot (capacity tariff) or the sun already delivers
    // the grid charging power, and only resumes once both are clearly lower for at least a minute.
    private static bool IsScheduledChargingPaused(HomeBatteryManagementInput input, HomeBatteryManagementState state, HomeBatteryManagementSettings settings)
    {
        if (input.HouseLoad >= ScheduledChargingMaximumHouseLoad || input.SolarPower > settings.GridChargingPower)
        {
            state.ScheduledChargingPausedSince = input.Now;
            return true;
        }

        if (state.ScheduledChargingPausedSince is { } pausedSince)
        {
            var canResume = input.HouseLoad < ScheduledChargingResumeHouseLoad
                && input.SolarPower <= settings.GridChargingPower - ScheduledChargingResumeSolarMargin
                && input.Now - pausedSince >= ScheduledChargingMinimumPause;

            if (!canResume)
            {
                return true;
            }

            state.ScheduledChargingPausedSince = null;
        }

        return false;
    }

    // A BMS may stop accepting charge below 99%: when the battery being grid-charged takes less than half of the
    // commanded power for a few minutes, it is marked as stalled until the grid charge request ends, so the next
    // battery (or nothing) takes over. This is a separate latch because the level latch would clear it below 95%.
    private static void DetectStalledCharging(HomeBatteryManagementInput input, HomeBatteryManagementState state)
    {
        var stallThreshold = state.LastGridChargePower / 2M;

        if (state.LastMode == HomeBatteryManagementMode.GridChargeSolarEdge && input.SolarEdgeBatteryPower < stallThreshold)
        {
            state.SolarEdgeStalledSince ??= input.Now;
            if (input.Now - state.SolarEdgeStalledSince.Value >= StalledChargingDuration)
            {
                state.SolarEdgeStalled = true;
                state.SolarEdgeStalledSince = null;
            }
        }
        else
        {
            state.SolarEdgeStalledSince = null;
        }

        if (state.LastMode == HomeBatteryManagementMode.GridChargeAnker && input.AnkerAcPower < stallThreshold)
        {
            state.AnkerStalledSince ??= input.Now;
            if (input.Now - state.AnkerStalledSince.Value >= StalledChargingDuration)
            {
                state.AnkerStalled = true;
                state.AnkerStalledSince = null;
            }
        }
        else
        {
            state.AnkerStalledSince = null;
        }
    }

    private static void ResetStalledDetection(HomeBatteryManagementState state)
    {
        state.SolarEdgeStalledSince = null;
        state.AnkerStalledSince = null;
    }

    private static void EndGridCharging(HomeBatteryManagementState state)
    {
        ResetStalledDetection(state);
        state.SolarEdgeStalled = false;
        state.AnkerStalled = false;
        state.ScheduledChargingPausedSince = null;
        state.ChargeLeader = null;
    }

    private static decimal RoundDown(decimal power, decimal step) => Math.Floor(power / step) * step;

    private static HomeBatteryManagementDecision? DecidePeak(HomeBatteryManagementInput input, HomeBatteryManagementState state, HomeBatteryManagementSettings settings)
    {
        if (!state.Peak.Active || state.SolarEdgeEmpty || !input.AnkerAvailable)
        {
            return null;
        }

        // The SolarEdge battery follows the grid meter up to its maximum, the Anker battery
        // adds a fixed amount for what is left so both never chase the same grid power.
        var ankerPower = input.BatteryDemand - input.SolarEdgeMaximumDischargePower(settings);
        ankerPower = Math.Min(ankerPower, input.AnkerMaximumDischargePower(settings));

        return new HomeBatteryManagementDecision
        {
            Mode = HomeBatteryManagementMode.Peak,
            SolarEdge = SolarEdgeCommand.SelfConsumption,
            Anker = ankerPower >= MinimumPower ? AnkerCommand.Setpoint((int)(Math.Round(ankerPower / AnkerPowerStep) * AnkerPowerStep)) : AnkerCommand.Hold
        };
    }

    private static HomeBatteryManagementDecision? DecideSurplus(HomeBatteryManagementInput input, HomeBatteryManagementState state, HomeBatteryManagementSettings settings)
    {
        var wasSurplus = state.LastMode is HomeBatteryManagementMode.SurplusToSolarEdge or HomeBatteryManagementMode.SurplusToAnker or HomeBatteryManagementMode.AllFull;
        var isSurplus = input.Surplus > SurplusThreshold || (wasSurplus && input.Surplus > -SurplusThreshold);
        if (!isSurplus)
        {
            return null;
        }

        if (!state.SolarEdgeFull)
        {
            return new HomeBatteryManagementDecision
            {
                Mode = HomeBatteryManagementMode.SurplusToSolarEdge,
                SolarEdge = SolarEdgeCommand.SelfConsumption,
                Anker = AnkerCommand.Hold
            };
        }

        if (input.AnkerAvailable && !state.AnkerFull)
        {
            // Everything the SolarEdge battery does not take any more: what is exported plus what the Anker already takes.
            var ankerChargePower = input.Surplus - Math.Max(0M, input.SolarEdgeBatteryPower);
            ankerChargePower = RoundDown(Math.Min(ankerChargePower, input.AnkerMaximumChargePower(settings)), AnkerPowerStep);

            return new HomeBatteryManagementDecision
            {
                Mode = HomeBatteryManagementMode.SurplusToAnker,
                SolarEdge = SolarEdgeCommand.Hold,
                Anker = ankerChargePower >= MinimumPower ? AnkerCommand.Setpoint(-(int)ankerChargePower) : AnkerCommand.Hold
            };
        }

        return new HomeBatteryManagementDecision
        {
            Mode = HomeBatteryManagementMode.AllFull,
            SolarEdge = SolarEdgeCommand.SelfConsumption,
            Anker = AnkerCommand.Hold
        };
    }

    private static HomeBatteryManagementDecision DecideImport(HomeBatteryManagementInput input, HomeBatteryManagementState state, HomeBatteryManagementSettings settings)
    {
        if (DecideDischargingBattery(input, state, settings) == HomeBattery.Anker)
        {
            return new HomeBatteryManagementDecision
            {
                Mode = HomeBatteryManagementMode.AnkerSelfConsumption,
                SolarEdge = SolarEdgeCommand.Hold,
                Anker = AnkerCommand.SelfConsumption
            };
        }

        return new HomeBatteryManagementDecision
        {
            Mode = HomeBatteryManagementMode.SolarEdgeSelfConsumption,
            SolarEdge = SolarEdgeCommand.SelfConsumption,
            Anker = AnkerCommand.Hold
        };
    }

    // Both batteries take turns, so their levels stay within BalanceStep of each other and both keep enough
    // energy to cover a peak together: the leader discharges until it is BalanceStep below the other battery.
    private static HomeBattery DecideDischargingBattery(HomeBatteryManagementInput input, HomeBatteryManagementState state, HomeBatteryManagementSettings settings)
    {
        if (!input.AnkerAvailable)
        {
            return HomeBattery.SolarEdge;
        }

        if (state.SolarEdgeEmpty)
        {
            // The empty latch only prevents flapping while the SolarEdge battery can still take over. With an empty
            // SolarEdge battery, whatever the Anker battery can deliver again is better than importing from the grid.
            var ankerCanDischarge = !state.AnkerEmpty || input.Now - state.AnkerLastSeenEmpty >= AnkerEmptyRetryDelay;

            return ankerCanDischarge ? HomeBattery.Anker : HomeBattery.SolarEdge;
        }

        if (state.AnkerEmpty || settings.BalanceStep <= 0)
        {
            return HomeBattery.SolarEdge;
        }

        var leader = state.DischargeLeader ?? (input.AnkerLevel > input.SolarEdgeLevel ? HomeBattery.Anker : HomeBattery.SolarEdge);

        if (leader == HomeBattery.SolarEdge && input.SolarEdgeLevel <= input.AnkerLevel - settings.BalanceStep)
        {
            leader = HomeBattery.Anker;
        }
        else if (leader == HomeBattery.Anker && input.AnkerLevel <= input.SolarEdgeLevel - settings.BalanceStep)
        {
            leader = HomeBattery.SolarEdge;
        }

        state.DischargeLeader = leader;

        // The house needs more than the Anker battery can deliver: the stronger SolarEdge battery takes over
        // until the demand is lower again, without changing whose turn it is.
        return leader == HomeBattery.Anker && state.AnkerOverloaded.Active ? HomeBattery.SolarEdge : leader;
    }

    // Returns the desired export limitation, or null to leave it as it is.
    private static bool? DecideExportLimitation(HomeBatteryManagementInput input, HomeBatteryManagementState state)
    {
        var batteryCharging = Math.Max(input.SolarEdgeBatteryPower, input.AnkerAvailable ? input.AnkerAcPower : 0M);

        // When only the Anker battery can still store energy, it needs to see the export to follow it.
        var ankerNeedsExport = state.SolarEdgeFull && input.AnkerAvailable && !state.AnkerFull;

        var shouldLimit = input.InjectionPrice < 0 && batteryCharging <= ExportLimitBatteryIdlePower && !ankerNeedsExport;
        var shouldReset = input.InjectionPrice >= 0 || batteryCharging > ExportLimitBatteryChargingPower || ankerNeedsExport;
        var canSwitch = input.Now - state.LastExportLimitSwitch >= ExportLimitMinimumSwitchInterval;

        if (!input.HasExportLimitation && shouldLimit)
        {
            state.ExportResetDecisions = 0;
            state.ExportLimitDecisions++;

            if (state.ExportLimitDecisions >= ExportLimitRequiredConsecutiveDecisions && canSwitch)
            {
                state.ExportLimitDecisions = 0;
                state.LastExportLimitSwitch = input.Now;
                return true;
            }
        }
        else if (input.HasExportLimitation && shouldReset)
        {
            state.ExportLimitDecisions = 0;
            state.ExportResetDecisions++;

            if (state.ExportResetDecisions >= ExportLimitRequiredConsecutiveDecisions && canSwitch)
            {
                state.ExportResetDecisions = 0;
                state.LastExportLimitSwitch = input.Now;
                return false;
            }
        }
        else
        {
            state.ExportLimitDecisions = 0;
            state.ExportResetDecisions = 0;
        }

        return null;
    }
}

public class HomeBatteryManagementSettings
{
    public int GridChargingPower { get; init; }
    public int AnkerMaximumPower { get; init; } = 3500;
    public int SolarEdgeMaximumDischargePower { get; init; } = 5000;

    // Maximum difference in level (%) between both batteries while discharging and grid charging;
    // 0 = SolarEdge first, then Anker.
    public int BalanceStep { get; init; } = 10;
}

public class HomeBatteryManagementInput
{
    public DateTime Now { get; init; }

    // All powers in W. SolarEdge/Anker battery power is positive when charging, grid power is positive when exporting.
    public decimal SolarPower { get; init; }
    public decimal SolarEdgeBatteryPower { get; init; }
    public decimal GridPower { get; init; }
    public decimal SolarEdgeLevel { get; init; }

    // Maximum discharge power reported by the SolarEdge battery, null means unknown.
    public decimal? SolarEdgeDischargeablePower { get; init; }

    public bool AnkerAvailable { get; init; }
    public decimal AnkerAcPower { get; init; }
    public decimal AnkerLevel { get; init; }

    // Lowest level (%) the Anker battery may discharge to, as configured on the device.
    public decimal AnkerMinimumLevel { get; init; }

    // Live limits reported by the Anker battery: 0 means it cannot charge/discharge right now, null means unknown.
    public decimal? AnkerRechargeablePower { get; init; }
    public decimal? AnkerDischargeablePower { get; init; }

    public GridChargeRequest? GridChargeRequest { get; init; }
    public decimal InjectionPrice { get; init; }
    public bool HasExportLimitation { get; init; }

    public decimal HouseLoad => Math.Max(0M, SolarPower - SolarEdgeBatteryPower - GridPower - (AnkerAvailable ? AnkerAcPower : 0M));
    public decimal Surplus => SolarPower - HouseLoad;
    public decimal BatteryDemand => HouseLoad - SolarPower;

    public decimal SolarEdgeMaximumDischargePower(HomeBatteryManagementSettings settings)
        => Math.Min(settings.SolarEdgeMaximumDischargePower, SolarEdgeDischargeablePower ?? settings.SolarEdgeMaximumDischargePower);

    public decimal AnkerMaximumChargePower(HomeBatteryManagementSettings settings)
        => Math.Max(0M, Math.Min(settings.AnkerMaximumPower, AnkerRechargeablePower ?? settings.AnkerMaximumPower));

    public decimal AnkerMaximumDischargePower(HomeBatteryManagementSettings settings)
        => Math.Max(0M, Math.Min(settings.AnkerMaximumPower, AnkerDischargeablePower ?? settings.AnkerMaximumPower));
}

public record GridChargeRequest(bool IsManual, int Power, DateTime Until);

public class HomeBatteryManagementState
{
    public HomeBatteryManagementMode? LastMode { get; set; }
    public bool SolarEdgeFull { get; set; }
    public bool SolarEdgeEmpty { get; set; }
    public bool AnkerFull { get; set; }
    public bool AnkerEmpty { get; set; }
    public decimal AnkerEmptyAtLevel { get; set; }
    public DateTime AnkerLastSeenEmpty { get; set; } = DateTime.MinValue;
    public HomeBattery? DischargeLeader { get; set; }
    public HomeBattery? ChargeLeader { get; set; }
    public DemandLatch Peak { get; } = new();
    public DemandLatch AnkerOverloaded { get; } = new();
    public bool SolarEdgeStalled { get; set; }
    public bool AnkerStalled { get; set; }
    public DateTime? SolarEdgeStalledSince { get; set; }
    public DateTime? AnkerStalledSince { get; set; }
    public decimal LastGridChargePower { get; set; }
    public DateTime? ScheduledChargingPausedSince { get; set; }
    public int ExportLimitDecisions { get; set; }
    public int ExportResetDecisions { get; set; }
    public DateTime LastExportLimitSwitch { get; set; } = DateTime.MinValue;

    public SolarEdgeCommand? LastSolarEdgeCommand { get; set; }
    public DateTime LastSolarEdgeCommandSent { get; set; } = DateTime.MinValue;
    public AnkerCommand? LastAnkerCommand { get; set; }
    public DateTime LastAnkerCommandSent { get; set; } = DateTime.MinValue;
    public bool AnkerSignMismatchLogged { get; set; }

    public DateTime? FailingSince { get; set; }
    public DateTime? LastFallbackApplied { get; set; }

    // A single failed read or write must not reset everything: only fall back once control has been
    // failing for a while, and then repeat the fallback at most every FallbackRepeatInterval.
    public bool RegisterFailure(DateTime now, TimeSpan fallbackAfter, TimeSpan fallbackRepeatInterval)
    {
        FailingSince ??= now;

        if (now - FailingSince.Value < fallbackAfter)
        {
            return false;
        }

        if (LastFallbackApplied is { } lastFallback && now - lastFallback < fallbackRepeatInterval)
        {
            return false;
        }

        LastFallbackApplied = now;
        return true;
    }

    public void RegisterSuccess()
    {
        FailingSince = null;
        LastFallbackApplied = null;
    }
}

// Becomes active once the demand stays above the threshold for 30 s, and inactive once it stays below the
// release threshold for 30 s, so short spikes and dips don't switch modes.
public class DemandLatch
{
    public bool Active { get; private set; }
    public DateTime? AboveSince { get; private set; }
    public DateTime? BelowSince { get; private set; }

    public void Update(DateTime now, decimal demand, decimal threshold, decimal releaseThreshold)
    {
        if (!Active)
        {
            BelowSince = null;

            if (demand > threshold)
            {
                AboveSince ??= now;
                Active = now - AboveSince.Value >= HomeBatteryManagementRules.PeakConfirmationDuration;
            }
            else
            {
                AboveSince = null;
            }
        }
        else
        {
            AboveSince = null;

            if (demand < releaseThreshold)
            {
                BelowSince ??= now;
                Active = now - BelowSince.Value < HomeBatteryManagementRules.PeakConfirmationDuration;
            }
            else
            {
                BelowSince = null;
            }
        }
    }
}

public enum HomeBattery
{
    SolarEdge,
    Anker
}

public enum HomeBatteryManagementMode
{
    GridChargeSolarEdge,
    GridChargeAnker,
    Peak,
    SurplusToSolarEdge,
    SurplusToAnker,
    AllFull,
    SolarEdgeSelfConsumption,
    AnkerSelfConsumption
}

public class HomeBatteryManagementDecision
{
    public HomeBatteryManagementMode Mode { get; init; }
    public required SolarEdgeCommand SolarEdge { get; init; }
    public required AnkerCommand Anker { get; init; }
    public bool StopManualCharging { get; init; }
    public bool? LimitExport { get; set; }
}

public enum SolarEdgeCommandType
{
    SelfConsumption,
    Hold,
    Charge
}

public record SolarEdgeCommand(SolarEdgeCommandType Type, int Power = 0, TimeSpan Duration = default)
{
    public static SolarEdgeCommand SelfConsumption => new(SolarEdgeCommandType.SelfConsumption);
    public static SolarEdgeCommand Hold => new(SolarEdgeCommandType.Hold);
    public static SolarEdgeCommand Charge(int power, TimeSpan duration) => new(SolarEdgeCommandType.Charge, power, duration);

    public override string ToString() => Type == SolarEdgeCommandType.Charge ? $"Charge {Power}W for {Duration:hh\\:mm}" : Type.ToString();
}

public enum AnkerCommandType
{
    SelfConsumption,
    Power
}

// Power: positive discharges, negative charges, zero keeps the battery idle (hold).
public record AnkerCommand(AnkerCommandType Type, int Power = 0)
{
    public static AnkerCommand SelfConsumption => new(AnkerCommandType.SelfConsumption);
    public static AnkerCommand Hold => new(AnkerCommandType.Power, 0);
    public static AnkerCommand Setpoint(int power) => new(AnkerCommandType.Power, power);

    public override string ToString() => Type == AnkerCommandType.SelfConsumption ? "SelfConsumption" : Power == 0 ? "Hold" : Power > 0 ? $"Discharge {Power}W" : $"Charge {-Power}W";
}
