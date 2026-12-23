using MijnThuis.Worker.Helpers;
using Shouldly;

namespace MijnThuis.Tests.StepDefinitions;

[Binding]
public class HomeBatteryManagementStepDefinitions
{
    private HomeBatteryManagementSettings _settings = CreateSettings(balanceStep: 10);

    private readonly HomeBatteryManagementState _state = new();
    private HomeBatteryManagementDecision? _decision;
    private readonly List<HomeBatteryManagementMode> _modesOfLastCheck = new();
    private DateTime _clock = new(2026, 12, 8, 12, 0, 0);

    private decimal _solarEdgeLevel;
    private decimal _ankerLevel;
    private decimal _ankerMinimumLevel;
    private bool _ankerAvailable = true;
    private decimal _solarPower;
    private decimal _solarEdgeBatteryPower;
    private decimal _ankerAcPower;
    private decimal _houseLoad;
    private decimal? _solarEdgeDischargeablePower;
    private decimal? _ankerRechargeablePower;
    private decimal? _ankerDischargeablePower;
    private decimal _injectionPrice = 5;
    private bool _hasExportLimitation;
    private GridChargeRequest? _gridChargeRequest;

    [Given("the battery balance step is {int}%")]
    public void GivenTheBatteryBalanceStepIs(int balanceStep) => _settings = CreateSettings(balanceStep);

    [Given("the SolarEdge battery is at {int}%")]
    public void GivenTheSolarEdgeBatteryIsAt(int level) => _solarEdgeLevel = level;

    [Given("the Anker battery is at {int}%")]
    public void GivenTheAnkerBatteryIsAt(int level) => _ankerLevel = level;

    [Given("the Anker battery has a configured minimum level of {int}%")]
    public void GivenTheAnkerBatteryHasAConfiguredMinimumLevelOf(int level) => _ankerMinimumLevel = level;

    [Given("the Anker battery is not available")]
    public void GivenTheAnkerBatteryIsNotAvailable() => _ankerAvailable = false;

    [Given("the solar panels produce {int}W")]
    public void GivenTheSolarPanelsProduce(int power) => _solarPower = power;

    [Given("the SolarEdge battery charges at {int}W")]
    public void GivenTheSolarEdgeBatteryChargesAt(int power) => _solarEdgeBatteryPower = power;

    [Given("the Anker battery charges at {int}W")]
    public void GivenTheAnkerBatteryChargesAt(int power) => _ankerAcPower = power;

    [Given("the SolarEdge battery can discharge at most {int}W")]
    public void GivenTheSolarEdgeBatteryCanDischargeAtMost(int power) => _solarEdgeDischargeablePower = power;

    [Given("the Anker battery can charge at most {int}W")]
    public void GivenTheAnkerBatteryCanChargeAtMost(int power) => _ankerRechargeablePower = power;

    [Given("the Anker battery can discharge at most {int}W")]
    public void GivenTheAnkerBatteryCanDischargeAtMost(int power) => _ankerDischargeablePower = power;

    [Given("the scheduled cheap period has ended")]
    public void GivenTheScheduledCheapPeriodHasEnded() => _gridChargeRequest = null;

    [Given("the house uses {int}W")]
    public void GivenTheHouseUses(int power) => _houseLoad = power;

    [Given("the injection price is {int} cents")]
    public void GivenTheInjectionPriceIs(int cents) => _injectionPrice = cents;

    [Given("export is limited")]
    public void GivenExportIsLimited() => _hasExportLimitation = true;

    [Given("a scheduled cheap period ends in {int} minutes")]
    public void GivenAScheduledCheapPeriodEndsIn(int minutes)
        => _gridChargeRequest = new GridChargeRequest(false, _settings.GridChargingPower, _clock.AddMinutes(minutes));

    [Given("manual grid charging is requested at {int}W for {int} minutes")]
    public void GivenManualGridChargingIsRequested(int power, int minutes)
        => _gridChargeRequest = new GridChargeRequest(true, power, _clock.AddMinutes(minutes));

    [Given("the batteries were checked")]
    [When("the batteries are checked")]
    public void WhenTheBatteriesAreChecked() => Check(1, 15);

    [Given("the batteries were checked {int} times every {int} seconds")]
    [When("the batteries are checked {int} times every {int} seconds")]
    public void WhenTheBatteriesAreCheckedRepeatedly(int times, int seconds) => Check(times, seconds);

    [Then("the mode should be {word}")]
    public void ThenTheModeShouldBe(string mode)
        => _decision!.Mode.ShouldBe(Enum.Parse<HomeBatteryManagementMode>(mode));

    [Then("the mode should have been {word} every time")]
    public void ThenTheModeShouldHaveBeenEveryTime(string mode)
        => _modesOfLastCheck.ShouldAllBe(x => x == Enum.Parse<HomeBatteryManagementMode>(mode));

    [Then("the SolarEdge battery should be {string}")]
    public void ThenTheSolarEdgeBatteryShouldBe(string command)
        => _decision!.SolarEdge.ToString().ShouldBe(command);

    [Then("the Anker battery should be {string}")]
    public void ThenTheAnkerBatteryShouldBe(string command)
        => _decision!.Anker.ToString().ShouldBe(command);

    [Then("manual charging should be stopped")]
    public void ThenManualChargingShouldBeStopped()
        => _decision!.StopManualCharging.ShouldBeTrue();

    [Then("export should be limited")]
    public void ThenExportShouldBeLimited()
        => _decision!.LimitExport.ShouldBe(true);

    [Then("export should be reset")]
    public void ThenExportShouldBeReset()
        => _decision!.LimitExport.ShouldBe(false);

    private static HomeBatteryManagementSettings CreateSettings(int balanceStep) => new()
    {
        GridChargingPower = 2000,
        AnkerMaximumPower = 3500,
        SolarEdgeMaximumDischargePower = 5000,
        BalanceStep = balanceStep
    };

    private void Check(int times, int seconds)
    {
        _modesOfLastCheck.Clear();

        for (var i = 0; i < times; i++)
        {
            // The grid power is whatever is left after solar, both batteries and the house.
            var ankerAcPower = _ankerAvailable ? _ankerAcPower : 0M;
            var gridPower = _solarPower - _solarEdgeBatteryPower - ankerAcPower - _houseLoad;

            var input = new HomeBatteryManagementInput
            {
                Now = _clock,
                SolarPower = _solarPower,
                SolarEdgeBatteryPower = _solarEdgeBatteryPower,
                GridPower = gridPower,
                SolarEdgeLevel = _solarEdgeLevel,
                SolarEdgeDischargeablePower = _solarEdgeDischargeablePower,
                AnkerAvailable = _ankerAvailable,
                AnkerAcPower = ankerAcPower,
                AnkerLevel = _ankerLevel,
                AnkerMinimumLevel = _ankerMinimumLevel,
                AnkerRechargeablePower = _ankerRechargeablePower,
                AnkerDischargeablePower = _ankerDischargeablePower,
                GridChargeRequest = _gridChargeRequest,
                InjectionPrice = _injectionPrice,
                HasExportLimitation = _hasExportLimitation
            };

            _decision = HomeBatteryManagementRules.Decide(input, _state, _settings);
            _modesOfLastCheck.Add(_decision.Mode);
            _clock = _clock.AddSeconds(seconds);
        }
    }
}
