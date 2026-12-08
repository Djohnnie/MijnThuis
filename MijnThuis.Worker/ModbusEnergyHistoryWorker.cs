using Microsoft.EntityFrameworkCore;
using MijnThuis.DataAccess;
using MijnThuis.Integrations.Solar;
using MijnThuis.Worker.Helpers;

namespace MijnThuis.Worker;

// Builds the quarter-hour solar energy history from Modbus power samples, filling in any
// periods the SolarEdge API did not provide so the home battery charging schedule keeps
// working without that API. It also records the Anker battery energy per quarter-hour, which
// corrects the SolarEdge consumption for the AC-coupled Anker battery behind its meter.
internal class ModbusEnergyHistoryWorker : BackgroundService
{
    private static readonly TimeSpan SampleInterval = TimeSpan.FromMinutes(1);

    private readonly IConfiguration _configuration;
    private readonly IServiceScopeFactory _serviceProvider;
    private readonly ILogger<ModbusEnergyHistoryWorker> _logger;

    public ModbusEnergyHistoryWorker(
        IConfiguration configuration,
        IServiceScopeFactory serviceProvider,
        ILogger<ModbusEnergyHistoryWorker> logger)
    {
        _configuration = configuration;
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var accumulator = new ModbusEnergyAccumulator();
        var ankerAccumulator = new AnkerEnergyAccumulator();
        var hasAnkerBattery = _configuration.GetValue("ANKER_BATTERY_CAPACITY", 0) > 0;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var serviceScope = _serviceProvider.CreateScope();
                var modbusService = serviceScope.ServiceProvider.GetRequiredService<IModbusService>();

                var data = await modbusService.GetBulkOverview();
                var completedSlots = accumulator.AddSample(DateTime.Now, data);

                if (completedSlots.Count > 0)
                {
                    var dbContext = serviceScope.ServiceProvider.GetRequiredService<MijnThuisDbContext>();

                    foreach (var slot in completedSlots)
                    {
                        if (await dbContext.SolarEnergyHistory.AnyAsync(x => x.Date == slot.Date, stoppingToken))
                        {
                            continue;
                        }

                        dbContext.SolarEnergyHistory.Add(slot);
                        _logger.LogInformation("Stored Modbus energy history for {Slot}: {Consumption}Wh consumed, {Production}Wh produced", slot.Date, slot.Consumption, slot.Production);
                    }

                    await dbContext.SaveChangesAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to collect Modbus energy history");
            }

            if (hasAnkerBattery)
            {
                await CollectAnkerEnergyHistory(ankerAccumulator, stoppingToken);
            }

            await Task.Delay(SampleInterval, stoppingToken);
        }
    }

    private async Task CollectAnkerEnergyHistory(AnkerEnergyAccumulator accumulator, CancellationToken stoppingToken)
    {
        try
        {
            using var serviceScope = _serviceProvider.CreateScope();
            var serviceProvider = serviceScope.ServiceProvider;
            var ankerModbusService = serviceProvider.GetRequiredService<IAnkerModbusService>();

            var overview = await ankerModbusService.GetOverview();
            var completedSlots = accumulator.AddSample(DateTime.Now, overview.CurrentAcPower);

            if (completedSlots.Count == 0)
            {
                return;
            }

            var dbContext = serviceProvider.GetRequiredService<MijnThuisDbContext>();

            foreach (var slot in completedSlots)
            {
                if (await dbContext.AnkerEnergyHistory.AnyAsync(x => x.Date == slot.Date, stoppingToken))
                {
                    continue;
                }

                dbContext.AnkerEnergyHistory.Add(slot);
                _logger.LogInformation("Stored Anker energy history for {Slot}: {Charge}Wh charged, {Discharge}Wh discharged", slot.Date, slot.ChargeEnergy, slot.DischargeEnergy);
            }

            await dbContext.SaveChangesAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to collect Anker energy history");
        }
    }
}
