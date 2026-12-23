using FakeItEasy;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using MijnThuis.DataAccess.Entities;
using MijnThuis.DataAccess.Repositories;
using MijnThuis.Integrations.Forecast;
using MijnThuis.Integrations.Solar;
using MijnThuis.Worker.Helpers;
using Shouldly;

namespace MijnThuis.Tests.Solar;

public class HomeBatteryManagementHelperTests
{
    private readonly IModbusService _modbusService = A.Fake<IModbusService>();
    private readonly IAnkerModbusService _ankerModbusService = A.Fake<IAnkerModbusService>();
    private readonly IFlagRepository _flagRepository = A.Fake<IFlagRepository>();
    private readonly IDayAheadEnergyPricesRepository _pricesRepository = A.Fake<IDayAheadEnergyPricesRepository>();
    private readonly ISolarPowerHistoryRepository _solarPowerHistoryRepository = A.Fake<ISolarPowerHistoryRepository>();

    public HomeBatteryManagementHelperTests()
    {
        A.CallTo(() => _flagRepository.GetManualHomeBatteryChargeFlag()).Returns(ManualHomeBatteryChargeFlag.Default);
        A.CallTo(() => _pricesRepository.GetCheapestEnergyPriceForTimestamp(A<DateTime>._)).Returns(new DayAheadCheapestEnergyPricesEntry());
        A.CallTo(() => _pricesRepository.GetEnergyPriceForTimestamp(A<DateTime>._)).Returns(new DayAheadEnergyPricesEntry { InjectionCentsPerKWh = 5 });
        SetSolarEdge(level: 50, storageControlMode: StorageControlMode.MaximizeSelfConsumption);
        SetAnker(level: 50, workMode: AnkerWorkMode.ThirdPartyControl);
    }

    [Fact]
    public async Task ExpiredManualChargingIsSwitchedOffAndNoGridChargingStarts()
    {
        A.CallTo(() => _flagRepository.GetManualHomeBatteryChargeFlag()).Returns(new ManualHomeBatteryChargeFlag
        {
            ShouldCharge = true,
            ChargeWattage = 2000,
            ChargeUntil = DateTime.Now.AddMinutes(-1)
        });
        var helper = CreateHelper();

        await helper.ControlBatteries(new HomeBatteryManagementState(), CancellationToken.None);

        A.CallTo(() => _flagRepository.SetManualHomeBatteryChargeFlag(false, 0, DateTime.MinValue)).MustHaveHappenedOnceExactly();
        A.CallTo(() => _modbusService.StartChargingBattery(A<TimeSpan>._, A<int>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task ManualChargingChargesTheSolarEdgeBatteryAndHoldsTheAnkerBattery()
    {
        A.CallTo(() => _flagRepository.GetManualHomeBatteryChargeFlag()).Returns(new ManualHomeBatteryChargeFlag
        {
            ShouldCharge = true,
            ChargeWattage = 1000,
            ChargeUntil = DateTime.Now.AddHours(10)
        });
        SetSolarEdge(level: 50, gridPower: -350);
        var helper = CreateHelper();

        await helper.ControlBatteries(new HomeBatteryManagementState(), CancellationToken.None);

        // The flag wattage is ignored: the grid import is kept at GRID_CHARGING_POWER (2000W). The house uses 350W,
        // so the battery gets 1650W rounded down to 1600W. Duration is capped at 8 hours.
        A.CallTo(() => _modbusService.StartChargingBattery(A<TimeSpan>.That.Matches(x => x <= TimeSpan.FromHours(8) && x > TimeSpan.FromHours(7.9)), 1600))
            .MustHaveHappenedOnceExactly();
        A.CallTo(() => _ankerModbusService.SetActivePower(0)).MustHaveHappenedOnceExactly();
        A.CallTo(() => _flagRepository.SetManualHomeBatteryChargeFlag(A<bool>._, A<int>._, A<DateTime>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task ManualChargingIsSwitchedOffWhenBothBatteriesAreFull()
    {
        A.CallTo(() => _flagRepository.GetManualHomeBatteryChargeFlag()).Returns(new ManualHomeBatteryChargeFlag
        {
            ShouldCharge = true,
            ChargeWattage = 2000,
            ChargeUntil = DateTime.Now.AddHours(1)
        });
        SetSolarEdge(level: 100);
        SetAnker(level: 100);
        var helper = CreateHelper();

        await helper.ControlBatteries(new HomeBatteryManagementState(), CancellationToken.None);

        A.CallTo(() => _flagRepository.SetManualHomeBatteryChargeFlag(false, 0, DateTime.MinValue)).MustHaveHappenedOnceExactly();
        A.CallTo(() => _modbusService.StartChargingBattery(A<TimeSpan>._, A<int>._)).MustNotHaveHappened();
        A.CallTo(() => _ankerModbusService.SetActivePower(A<int>.That.Matches(x => x < 0))).MustNotHaveHappened();
    }

    [Fact]
    public async Task UnchangedCommandsAreNotResentWithinTheRefreshInterval()
    {
        var state = new HomeBatteryManagementState();
        SetAnker(level: 50, workMode: AnkerWorkMode.ThirdPartyControl, activePowerControl: 0);
        var helper = CreateHelper();

        await helper.ControlBatteries(state, CancellationToken.None);
        await helper.ControlBatteries(state, CancellationToken.None);

        A.CallTo(() => _modbusService.StopChargingBattery()).MustHaveHappenedOnceExactly();
        A.CallTo(() => _ankerModbusService.SetActivePower(0)).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task CommandIsResentWhenTheBatteryReportsAnotherMode()
    {
        var state = new HomeBatteryManagementState();
        var helper = CreateHelper();

        await helper.ControlBatteries(state, CancellationToken.None);
        SetAnker(level: 50, workMode: AnkerWorkMode.SelfConsumption);
        await helper.ControlBatteries(state, CancellationToken.None);

        A.CallTo(() => _ankerModbusService.SetActivePower(0)).MustHaveHappenedTwiceExactly();
    }

    [Fact]
    public async Task UnreachableAnkerBatteryFallsBackToSolarEdgeOnlyBehaviour()
    {
        A.CallTo(() => _ankerModbusService.GetBulkOverview()).Throws(new HttpRequestException("Anker offline"));
        SetSolarEdge(level: 1, gridPower: -800);
        var helper = CreateHelper();

        await helper.ControlBatteries(new HomeBatteryManagementState(), CancellationToken.None);

        A.CallTo(() => _modbusService.StopChargingBattery()).MustHaveHappenedOnceExactly();
        A.CallTo(() => _modbusService.HoldBattery(A<TimeSpan>._)).MustNotHaveHappened();
        A.CallTo(() => _ankerModbusService.SetSelfConsumption()).MustNotHaveHappened();
    }

    [Fact]
    public async Task UnreachableAnkerBatteryInSelfConsumptionIsStillAskedToHold()
    {
        A.CallTo(() => _ankerModbusService.GetBulkOverview()).Throws(new HttpRequestException("Anker offline"));
        var state = new HomeBatteryManagementState
        {
            LastAnkerCommand = AnkerCommand.SelfConsumption,
            LastAnkerCommandSent = DateTime.Now
        };
        var helper = CreateHelper();

        await helper.ControlBatteries(state, CancellationToken.None);
        await helper.ControlBatteries(state, CancellationToken.None);

        A.CallTo(() => _ankerModbusService.SetActivePower(0)).MustHaveHappenedOnceExactly();
        state.LastAnkerCommand.ShouldBe(AnkerCommand.Hold);
    }

    [Fact]
    public async Task HoldIsAlwaysSentBeforeTheOtherBatteryStartsFollowingTheGrid()
    {
        var calls = new List<string>();
        A.CallTo(() => _modbusService.HoldBattery(A<TimeSpan>._)).Invokes(() => calls.Add("SE hold"));
        A.CallTo(() => _ankerModbusService.SetSelfConsumption()).Invokes(() => calls.Add("ANK self-consumption"));
        SetSolarEdge(level: 1, gridPower: -800);
        var helper = CreateHelper();

        await helper.ControlBatteries(new HomeBatteryManagementState(), CancellationToken.None);

        calls.ShouldBe(new[] { "SE hold", "ANK self-consumption" });
    }

    [Fact]
    public async Task FallbackPutsSolarEdgeInSelfConsumptionAndHoldsTheAnkerBattery()
    {
        A.CallTo(() => _modbusService.StopChargingBattery()).Throws(new HttpRequestException("SolarEdge offline"));
        var state = new HomeBatteryManagementState { LastMode = HomeBatteryManagementMode.Peak };
        var helper = CreateHelper();

        await helper.ApplyFallback(state);

        A.CallTo(() => _ankerModbusService.SetActivePower(0)).MustHaveHappenedOnceExactly();
        state.LastMode.ShouldBeNull();
    }

    [Fact]
    public void FallbackOnlyHappensAfterControlKeepsFailingAndIsNotRepeatedEveryIteration()
    {
        var state = new HomeBatteryManagementState();
        var start = new DateTime(2026, 12, 8, 12, 0, 0);
        var twoMinutes = TimeSpan.FromMinutes(2);

        state.RegisterFailure(start, twoMinutes, twoMinutes).ShouldBeFalse();
        state.RegisterFailure(start.AddSeconds(105), twoMinutes, twoMinutes).ShouldBeFalse();
        state.RegisterFailure(start.AddSeconds(120), twoMinutes, twoMinutes).ShouldBeTrue();
        state.RegisterFailure(start.AddSeconds(135), twoMinutes, twoMinutes).ShouldBeFalse();
        state.RegisterFailure(start.AddSeconds(240), twoMinutes, twoMinutes).ShouldBeTrue();

        state.RegisterSuccess();
        state.RegisterFailure(start.AddSeconds(255), twoMinutes, twoMinutes).ShouldBeFalse();
    }

    [Fact]
    public async Task PrepareCheapestPeriodsFillsInMissingPeriodsOnly()
    {
        var today = DateTime.Today;
        var prices = Enumerable.Range(0, 4)
            .Select(i => new DayAheadEnergyPricesEntry
            {
                From = today.AddMinutes(i * 15),
                To = today.AddMinutes((i + 1) * 15).AddSeconds(-1),
                EuroPerMWh = 100 - i * 10
            })
            .ToList();
        A.CallTo(() => _pricesRepository.GetEnergyPriceForDate(today, A<CancellationToken>._)).Returns(prices);
        A.CallTo(() => _pricesRepository.GetEnergyPriceForDate(today.AddDays(1), A<CancellationToken>._))
            .Returns(new List<DayAheadEnergyPricesEntry>());
        A.CallTo(() => _pricesRepository.GetCheapestEnergyPriceForDate(today, A<CancellationToken>._))
            .Returns(new List<DayAheadCheapestEnergyPricesEntry>
            {
                new() { From = prices[0].From, To = prices[0].To },
                new() { From = prices[1].From, To = prices[1].To }
            });
        var helper = CreateHelper();

        await helper.PrepareCheapestPeriods(CancellationToken.None);

        A.CallTo(() => _pricesRepository.AddCheapestEnergyPrices(
                A<IEnumerable<DayAheadCheapestEnergyPricesEntry>>.That.Matches(x =>
                    x.Count() == 2 &&
                    x.Any(p => p.From == prices[2].From && p.Order == 2) &&
                    x.Any(p => p.From == prices[3].From && p.Order == 1)),
                A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task PrepareCheapestPeriodsDoesNothingWhenAllPeriodsExist()
    {
        var today = DateTime.Today;
        var price = new DayAheadEnergyPricesEntry { From = today, To = today.AddMinutes(15).AddSeconds(-1), EuroPerMWh = 100 };
        A.CallTo(() => _pricesRepository.GetEnergyPriceForDate(A<DateTime>._, A<CancellationToken>._))
            .Returns(new List<DayAheadEnergyPricesEntry> { price });
        A.CallTo(() => _pricesRepository.GetCheapestEnergyPriceForDate(A<DateTime>._, A<CancellationToken>._))
            .Returns(new List<DayAheadCheapestEnergyPricesEntry> { new() { From = price.From, To = price.To } });
        var helper = CreateHelper();

        await helper.PrepareCheapestPeriods(CancellationToken.None);

        A.CallTo(() => _pricesRepository.AddCheapestEnergyPrices(A<IEnumerable<DayAheadCheapestEnergyPricesEntry>>._, A<CancellationToken>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task ScheduleChargesCheapestPeriodWhenBatteriesWouldDropBelowMinimum()
    {
        SetupSchedule(solarEdgeLevel: 12, ankerLevel: 12, consumptionPerQuarter: 500);
        var cheapest = new DayAheadCheapestEnergyPricesEntry { Id = Guid.NewGuid() };
        A.CallTo(() => _pricesRepository.GetCheapestEnergyPriceUpToTimestamp(A<DateTime>._)).Returns(cheapest);
        var helper = CreateHelper();

        await helper.UpdateChargingSchedule(CancellationToken.None);

        A.CallTo(() => _pricesRepository.SetEnergyPriceShouldCharge(cheapest.Id, true)).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task ScheduleUnschedulesOnlyMostExpensivePeriodWhenBatteriesStayWellAboveMinimum()
    {
        SetupSchedule(solarEdgeLevel: 80, ankerLevel: 80, consumptionPerQuarter: 0);
        var mostExpensive = new DayAheadCheapestEnergyPricesEntry { Id = Guid.NewGuid(), ShouldCharge = true };
        A.CallTo(() => _pricesRepository.GetMostExpensiveEnergyPriceUpToTimestamp(A<DateTime>._)).Returns(mostExpensive);
        var helper = CreateHelper();

        await helper.UpdateChargingSchedule(CancellationToken.None);

        A.CallTo(() => _pricesRepository.SetEnergyPriceShouldCharge(mostExpensive.Id, false)).MustHaveHappenedOnceExactly();
        A.CallTo(() => _pricesRepository.SetEnergyPriceShouldCharge(A<Guid>._, true)).MustNotHaveHappened();
    }

    [Theory]
    // 10kWh SolarEdge + 10kWh Anker at 2000W grid charging: one period adds 2.5%, so the dead band is [10%, 12.5%).
    [InlineData(4, 18)]
    // The SolarEdge battery alone is below the minimum, but the combined level is not.
    [InlineData(0, 22)]
    public async Task ScheduleLeavesFlagsUntouchedWhenCombinedLevelIsJustAboveMinimum(int solarEdgeLevel, int ankerLevel)
    {
        SetupSchedule(solarEdgeLevel, ankerLevel, consumptionPerQuarter: 0);
        var helper = CreateHelper();

        await helper.UpdateChargingSchedule(CancellationToken.None);

        A.CallTo(() => _pricesRepository.SetEnergyPriceShouldCharge(A<Guid>._, A<bool>._)).MustNotHaveHappened();
    }

    private void SetupSchedule(int solarEdgeLevel, int ankerLevel, int consumptionPerQuarter)
    {
        A.CallTo(() => _modbusService.GetBatteryLevel())
            .Returns(new BatteryLevel { Level = solarEdgeLevel, MaxEnergy = 10000 });
        A.CallTo(() => _ankerModbusService.GetBatteryLevel())
            .Returns(new BatteryLevel { Level = ankerLevel });
        A.CallTo(() => _solarPowerHistoryRepository.GetAverageEnergyConsumption(A<DateTime>._, A<CancellationToken>._))
            .Returns(Enumerable.Range(0, 96)
                .Select(i => new ConsumptionPerFifteenMinutes { TimeOfDay = TimeSpan.FromMinutes(i * 15), Consumption = consumptionPerQuarter })
                .ToList());
        A.CallTo(() => _pricesRepository.GetCheapestEnergyPriceForTimestamp(A<DateTime>._))
            .Returns(new DayAheadCheapestEnergyPricesEntry { EuroPerMWh = 100 });
    }

    [Fact]
    public async Task TheMaximumPowerReportedByTheSolarEdgeBatteryIsUsedAsPeakThreshold()
    {
        A.CallTo(() => _modbusService.GetBulkOverview()).Returns(new ModbusDataSet
        {
            BatteryLevel = 50,
            BatteryMaxDischargePower = 4500,
            CurrentGridPower = -4900,
            StorageControlMode = StorageControlMode.MaximizeSelfConsumption
        });
        var state = new HomeBatteryManagementState();
        state.Peak.Update(DateTime.Now.AddMinutes(-1), 4900, 4500, 4000);

        await CreateHelper().ControlBatteries(state, CancellationToken.None);

        state.LastMode.ShouldBe(HomeBatteryManagementMode.Peak);
        A.CallTo(() => _ankerModbusService.SetActivePower(400)).MustHaveHappenedOnceExactly();
    }

    [Theory]
    [InlineData(0, 20, false, HomeBatteryManagementMode.AnkerSelfConsumption)]
    [InlineData(0, 20, true, HomeBatteryManagementMode.SolarEdgeSelfConsumption)]
    [InlineData(10, 5, true, HomeBatteryManagementMode.SolarEdgeSelfConsumption)]
    [InlineData(5, 5, true, HomeBatteryManagementMode.AnkerSelfConsumption)]
    public async Task TheMinimumLevelConfiguredOnTheAnkerBatteryIsUsed(int dischargeLimit, int reserve, bool isReserveEnabled, HomeBatteryManagementMode expectedMode)
    {
        SetSolarEdge(level: 0, gridPower: -800);
        A.CallTo(() => _ankerModbusService.GetBulkOverview()).Returns(new AnkerModbusDataSet
        {
            BatteryLevel = 6,
            WorkMode = AnkerWorkMode.ThirdPartyControl,
            DischargeLimitSoc = dischargeLimit,
            ReserveSoc = reserve,
            IsBackupReserveEnabled = isReserveEnabled
        });
        var state = new HomeBatteryManagementState();

        await CreateHelper().ControlBatteries(state, CancellationToken.None);

        state.LastMode.ShouldBe(expectedMode);
    }

    // Grid power > 0 is export. Without solar, a negative grid power is the house load.
    private void SetSolarEdge(decimal level, decimal gridPower = -300, StorageControlMode storageControlMode = StorageControlMode.MaximizeSelfConsumption)
    {
        A.CallTo(() => _modbusService.GetBulkOverview()).Returns(new ModbusDataSet
        {
            BatteryLevel = level,
            CurrentGridPower = gridPower,
            StorageControlMode = storageControlMode
        });
    }

    private void SetAnker(decimal level, AnkerWorkMode workMode = AnkerWorkMode.ThirdPartyControl, decimal activePowerControl = 0)
    {
        A.CallTo(() => _ankerModbusService.GetBulkOverview()).Returns(new AnkerModbusDataSet
        {
            BatteryLevel = level,
            WorkMode = workMode,
            ActivePowerControl = activePowerControl
        });
    }

    private HomeBatteryManagementHelper CreateHelper()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["GRID_CHARGING_POWER"] = "2000",
                ["ANKER_BATTERY_CAPACITY"] = "10000"
            })
            .Build();

        return new HomeBatteryManagementHelper(
            A.Fake<IForecastService>(),
            _modbusService,
            _ankerModbusService,
            configuration,
            new MemoryCache(new MemoryCacheOptions()),
            _pricesRepository,
            _solarPowerHistoryRepository,
            A.Fake<IEnergyForecastsRepository>(),
            _flagRepository,
            NullLogger<HomeBatteryManagementHelper>.Instance);
    }
}
