namespace MijnThuis.Worker.Helpers;

// Pure decision logic for HomeBatteryManagementHelper: no I/O, so every scenario can be tested in isolation.
// The full rule set is documented at the top of HomeBatteryManagementHelper.cs.
public static class HomeBatteryManagementRules
{
    public const decimal FullLevel = 99M;
    public const decimal NotFullAnymoreLevel = 95M;
    public const decimal EmptyLevel = 2M;
    public const decimal NotEmptyAnymoreLevel = 10M;
    public const decimal MinimumPower = 100M;
    public const decimal SurplusThreshold = 100M;
    public const decimal PeakHysteresis = 500M;
    public const decimal ScheduledChargingMaximumHouseLoad = 1000M;
    public const decimal SolarEdgeMaximumChargePower = 5000M;
    public const decimal ExportLimitBatteryIdlePower = 100M;
    public const decimal ExportLimitBatteryChargingPower = 250M;
    public const int ExportLimitRequiredConsecutiveDecisions = 2;
    public static readonly TimeSpan PeakConfirmationDuration = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan StalledChargingDuration = TimeSpan.FromMinutes(3);
    public static readonly TimeSpan MinimumChargingDuration = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan MaximumChargingDuration = TimeSpan.FromHours(8);
    public static readonly TimeSpan ExportLimitMinimumSwitchInterval = TimeSpan.FromMinutes(10);

    public static HomeBatteryManagementDecision Decide(HomeBatteryManagementInput input, HomeBatteryManagementState state, HomeBatteryManagementSettings settings)
    {
        UpdateLevelLatches(input, state);
        UpdatePeakLatch(input, state, settings);

        var decision = DecideGridCharging(input, state, settings)
            ?? DecidePeak(input, state, settings)
            ?? DecideSurplus(input, state, settings)
            ?? DecideImport(input, state);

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
    }

    private static void UpdatePeakLatch(HomeBatteryManagementInput input, HomeBatteryManagementState state, HomeBatteryManagementSettings settings)
    {
        if (!state.PeakActive)
        {
            state.PeakBelowSince = null;

            if (input.BatteryDemand > settings.PeakThreshold)
            {
                state.PeakAboveSince ??= input.Now;
                state.PeakActive = input.Now - state.PeakAboveSince.Value >= PeakConfirmationDuration;
            }
            else
            {
                state.PeakAboveSince = null;
            }
        }
        else
        {
            state.PeakAboveSince = null;

            if (input.BatteryDemand < settings.PeakThreshold - PeakHysteresis)
            {
                state.PeakBelowSince ??= input.Now;
                state.PeakActive = input.Now - state.PeakBelowSince.Value < PeakConfirmationDuration;
            }
            else
            {
                state.PeakBelowSince = null;
            }
        }
    }

    private static HomeBatteryManagementDecision? DecideGridCharging(HomeBatteryManagementInput input, HomeBatteryManagementState state, HomeBatteryManagementSettings settings)
    {
        var request = input.GridChargeRequest;
        if (request is null)
        {
            ResetStalledDetection(state);
            return null;
        }

        var timeRemaining = request.Until - input.Now;
        if (timeRemaining < MinimumChargingDuration)
        {
            ResetStalledDetection(state);
            return null;
        }

        if (!request.IsManual && (input.HouseLoad >= ScheduledChargingMaximumHouseLoad || input.SolarPower > settings.GridChargingPower))
        {
            ResetStalledDetection(state);
            return null;
        }

        DetectStalledCharging(input, state);

        // Keep the grid import at the requested power: solar covers the house first, the rest goes to the battery.
        var chargePower = request.Power + input.SolarPower - input.HouseLoad;
        var duration = timeRemaining > MaximumChargingDuration ? MaximumChargingDuration : timeRemaining;

        if (!state.SolarEdgeFull)
        {
            chargePower = Math.Min(chargePower, SolarEdgeMaximumChargePower);
            if (chargePower < MinimumPower)
            {
                return null;
            }

            return new HomeBatteryManagementDecision
            {
                Mode = HomeBatteryManagementMode.GridChargeSolarEdge,
                SolarEdge = SolarEdgeCommand.Charge((int)Math.Round(chargePower), duration),
                Anker = AnkerCommand.Hold
            };
        }

        if (input.AnkerAvailable && !state.AnkerFull)
        {
            chargePower = Math.Min(chargePower, input.AnkerMaximumChargePower(settings));
            if (chargePower < MinimumPower)
            {
                return null;
            }

            return new HomeBatteryManagementDecision
            {
                Mode = HomeBatteryManagementMode.GridChargeAnker,
                SolarEdge = SolarEdgeCommand.Hold,
                Anker = AnkerCommand.Setpoint(-(int)Math.Round(chargePower))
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

    // A BMS may stop accepting charge below 99%: when the battery being grid-charged keeps (almost)
    // no power for a few minutes, it is treated as full so the next battery (or nothing) takes over.
    private static void DetectStalledCharging(HomeBatteryManagementInput input, HomeBatteryManagementState state)
    {
        if (state.LastMode == HomeBatteryManagementMode.GridChargeSolarEdge && input.SolarEdgeBatteryPower < MinimumPower)
        {
            state.SolarEdgeStalledSince ??= input.Now;
            if (input.Now - state.SolarEdgeStalledSince.Value >= StalledChargingDuration)
            {
                state.SolarEdgeFull = true;
                state.SolarEdgeStalledSince = null;
            }
        }
        else
        {
            state.SolarEdgeStalledSince = null;
        }

        if (state.LastMode == HomeBatteryManagementMode.GridChargeAnker && input.AnkerAcPower < MinimumPower)
        {
            state.AnkerStalledSince ??= input.Now;
            if (input.Now - state.AnkerStalledSince.Value >= StalledChargingDuration)
            {
                state.AnkerFull = true;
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

    private static HomeBatteryManagementDecision? DecidePeak(HomeBatteryManagementInput input, HomeBatteryManagementState state, HomeBatteryManagementSettings settings)
    {
        if (!state.PeakActive || state.SolarEdgeEmpty || !input.AnkerAvailable)
        {
            return null;
        }

        // The SolarEdge battery follows the grid meter up to its maximum, the Anker battery
        // adds a fixed amount for what is left so both never chase the same grid power.
        var ankerPower = input.BatteryDemand - settings.SolarEdgeMaximumDischargePower;
        ankerPower = Math.Min(ankerPower, input.AnkerMaximumDischargePower(settings));

        return new HomeBatteryManagementDecision
        {
            Mode = HomeBatteryManagementMode.Peak,
            SolarEdge = SolarEdgeCommand.SelfConsumption,
            Anker = ankerPower >= MinimumPower ? AnkerCommand.Setpoint((int)Math.Round(ankerPower)) : AnkerCommand.Hold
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
            ankerChargePower = Math.Min(ankerChargePower, input.AnkerMaximumChargePower(settings));

            return new HomeBatteryManagementDecision
            {
                Mode = HomeBatteryManagementMode.SurplusToAnker,
                SolarEdge = SolarEdgeCommand.Hold,
                Anker = ankerChargePower >= MinimumPower ? AnkerCommand.Setpoint(-(int)Math.Round(ankerChargePower)) : AnkerCommand.Hold
            };
        }

        return new HomeBatteryManagementDecision
        {
            Mode = HomeBatteryManagementMode.AllFull,
            SolarEdge = SolarEdgeCommand.SelfConsumption,
            Anker = AnkerCommand.Hold
        };
    }

    private static HomeBatteryManagementDecision DecideImport(HomeBatteryManagementInput input, HomeBatteryManagementState state)
    {
        if (state.SolarEdgeEmpty && input.AnkerAvailable)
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
    public int PeakThreshold { get; init; } = 5000;
}

public class HomeBatteryManagementInput
{
    public DateTime Now { get; init; }

    // All powers in W. SolarEdge/Anker battery power is positive when charging, grid power is positive when exporting.
    public decimal SolarPower { get; init; }
    public decimal SolarEdgeBatteryPower { get; init; }
    public decimal GridPower { get; init; }
    public decimal SolarEdgeLevel { get; init; }

    public bool AnkerAvailable { get; init; }
    public decimal AnkerAcPower { get; init; }
    public decimal AnkerLevel { get; init; }
    public decimal AnkerRechargeablePower { get; init; }
    public decimal AnkerDischargeablePower { get; init; }

    public GridChargeRequest? GridChargeRequest { get; init; }
    public decimal InjectionPrice { get; init; }
    public bool HasExportLimitation { get; init; }

    public decimal HouseLoad => Math.Max(0M, SolarPower - SolarEdgeBatteryPower - GridPower - (AnkerAvailable ? AnkerAcPower : 0M));
    public decimal Surplus => SolarPower - HouseLoad;
    public decimal BatteryDemand => HouseLoad - SolarPower;

    public decimal AnkerMaximumChargePower(HomeBatteryManagementSettings settings)
        => AnkerRechargeablePower > 0 ? Math.Min(settings.AnkerMaximumPower, AnkerRechargeablePower) : settings.AnkerMaximumPower;

    public decimal AnkerMaximumDischargePower(HomeBatteryManagementSettings settings)
        => AnkerDischargeablePower > 0 ? Math.Min(settings.AnkerMaximumPower, AnkerDischargeablePower) : settings.AnkerMaximumPower;
}

public record GridChargeRequest(bool IsManual, int Power, DateTime Until);

public class HomeBatteryManagementState
{
    public HomeBatteryManagementMode? LastMode { get; set; }
    public bool SolarEdgeFull { get; set; }
    public bool SolarEdgeEmpty { get; set; }
    public bool AnkerFull { get; set; }
    public bool PeakActive { get; set; }
    public DateTime? PeakAboveSince { get; set; }
    public DateTime? PeakBelowSince { get; set; }
    public DateTime? SolarEdgeStalledSince { get; set; }
    public DateTime? AnkerStalledSince { get; set; }
    public int ExportLimitDecisions { get; set; }
    public int ExportResetDecisions { get; set; }
    public DateTime LastExportLimitSwitch { get; set; } = DateTime.MinValue;

    public SolarEdgeCommand? LastSolarEdgeCommand { get; set; }
    public DateTime LastSolarEdgeCommandSent { get; set; } = DateTime.MinValue;
    public AnkerCommand? LastAnkerCommand { get; set; }
    public DateTime LastAnkerCommandSent { get; set; } = DateTime.MinValue;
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
