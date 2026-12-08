using FakeItEasy;
using Microsoft.Extensions.Logging.Abstractions;
using MijnThuis.Application.Solar.Queries;
using MijnThuis.Contracts.Solar;
using MijnThuis.Integrations.Solar;
using Shouldly;
using Xunit;

namespace MijnThuis.Tests.Solar;

public class GetMinimalSolarOverviewQueryHandlerTests
{
    private readonly IModbusService _modbusService = A.Fake<IModbusService>();
    private readonly IAnkerModbusService _ankerModbusService = A.Fake<IAnkerModbusService>();

    public GetMinimalSolarOverviewQueryHandlerTests()
    {
        A.CallTo(() => _modbusService.GetBatteryLevel()).Returns(new BatteryLevel { Level = 75M, Health = 95M });
    }

    [Theory]
    [InlineData(4000, 1000, 1300, 1200)]
    [InlineData(4000, 1000, -850, 1500)]
    [InlineData(0, -2000, -950, 1500)]
    [InlineData(0, 500, -2000, 500)]
    [InlineData(0, 0, -2000, 500)]
    [InlineData(0, 0, 2150, 400)]
    [InlineData(1500, 0, 15, 800)]
    [InlineData(0, 0, 0, 350)]
    public async Task HouseConsumptionAndPowerFlowsAddUp(int pvPower, int solarEdgeBatteryPower, int ankerAcPower, int housePower)
    {
        var gridExportPower = pvPower - solarEdgeBatteryPower - ankerAcPower - housePower;
        A.CallTo(() => _modbusService.GetOverview()).Returns(SimulateSolarEdgeProxy(pvPower, solarEdgeBatteryPower, gridExportPower));
        A.CallTo(() => _ankerModbusService.GetOverview()).Returns(new AnkerBatteryOverview
        {
            CurrentBatteryPower = ankerAcPower * 0.95M,
            CurrentAcPower = ankerAcPower
        });
        var handler = new GetMinimalSolarOverviewQueryHandler(
            _modbusService, _ankerModbusService, NullLogger<GetMinimalSolarOverviewQueryHandler>.Instance);

        var response = await handler.Handle(new GetMinimalSolarOverviewQuery(), CancellationToken.None);

        response.CurrentConsumptionPower.ShouldBe(housePower / 1000M);
        response.CurrentAnkerBatteryPower.ShouldBe(ankerAcPower / 1000M);
        var powerIn = response.CurrentSolarPower + response.CurrentGridPower;
        var powerOut = response.CurrentConsumptionPower + response.CurrentBatteryPower + response.CurrentAnkerBatteryPower;
        powerOut.ShouldBe(powerIn);
    }

    private static SolarOverview SimulateSolarEdgeProxy(int pvPower, int batteryPower, int gridExportPower)
    {
        var inverterAcPower = pvPower - batteryPower;

        return new SolarOverview
        {
            CurrentSolarPower = Math.Max(0, inverterAcPower + batteryPower),
            CurrentBatteryPower = batteryPower,
            CurrentGridPower = gridExportPower,
            CurrentConsumptionPower = Math.Max(0, inverterAcPower - gridExportPower)
        };
    }
}
