using MediatR;
using Microsoft.Extensions.Logging;
using MijnThuis.Contracts.Solar;
using MijnThuis.Integrations.Solar;

namespace MijnThuis.Application.Solar.Queries;

public class GetMinimalSolarOverviewQueryHandler : IRequestHandler<GetMinimalSolarOverviewQuery, GetSolarOverviewResponse>
{
    private readonly IModbusService _modbusService;
    private readonly IAnkerModbusService _ankerModbusService;
    private readonly ILogger<GetMinimalSolarOverviewQueryHandler> _logger;

    public GetMinimalSolarOverviewQueryHandler(
        IModbusService modbusService,
        IAnkerModbusService ankerModbusService,
        ILogger<GetMinimalSolarOverviewQueryHandler> logger)
    {
        _modbusService = modbusService;
        _ankerModbusService = ankerModbusService;
        _logger = logger;
    }

    public async Task<GetSolarOverviewResponse> Handle(GetMinimalSolarOverviewQuery request, CancellationToken cancellationToken)
    {
        var ankerTask = _ankerModbusService.TryGetOverview(_logger);
        var solarResult = await _modbusService.GetOverview();
        var batteryResult = await _modbusService.GetBatteryLevel();
        var ankerResult = await ankerTask;

        var result = new GetSolarOverviewResponse();
        result.CurrentSolarPower = solarResult.CurrentSolarPower / 1000M;
        result.CurrentBatteryPower = solarResult.CurrentBatteryPower / 1000M;
        result.CurrentGridPower = -solarResult.CurrentGridPower / 1000M;
        result.CurrentConsumptionPower = ankerResult.CorrectConsumption(solarResult.CurrentConsumptionPower) / 1000M;
        result.BatteryLevel = (int)Math.Round(batteryResult.Level);
        result.BatteryHealth = (int)Math.Round(batteryResult.Health);
        result.BatteryMaxEnergy = (int)Math.Round(batteryResult.MaxEnergy);
        result.HasExportLimitation = solarResult.HasExportLimitation;
        result.MapAnkerBattery(ankerResult);

        return result;
    }
}
