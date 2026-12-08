using MijnThuis.Worker.Helpers;
using System.Diagnostics;

namespace MijnThuis.Worker;

// Controls the SolarEdge and Anker home batteries every 15 seconds and plans grid charging every
// ITERATION_IN_MINUTES. All rules are documented at the top of HomeBatteryManagementHelper.cs.
public class HomeBatteryManagementWorker : BackgroundService
{
    private static readonly TimeSpan ControlInterval = TimeSpan.FromSeconds(15);

    private readonly IConfiguration _configuration;
    private readonly IServiceScopeFactory _serviceProvider;
    private readonly ILogger<HomeBatteryManagementWorker> _logger;
    private readonly HomeBatteryManagementState _state = new();

    public HomeBatteryManagementWorker(
        IConfiguration configuration,
        IServiceScopeFactory serviceProvider,
        ILogger<HomeBatteryManagementWorker> logger)
    {
        _configuration = configuration;
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var scheduleInterval = TimeSpan.FromMinutes(Math.Max(1, _configuration.GetValue<int>("ITERATION_IN_MINUTES")));
        var nextScheduleUpdate = DateTime.MinValue;

        while (!stoppingToken.IsCancellationRequested)
        {
            var startTimer = Stopwatch.GetTimestamp();

            using (var serviceScope = _serviceProvider.CreateScope())
            {
                var helper = serviceScope.ServiceProvider.GetRequiredService<IHomeBatteryManagementHelper>();

                try
                {
                    await helper.ControlBatteries(_state, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Home battery control failed: {Message}", ex.Message);
                    await helper.ApplyFallback(_state);
                }

                if (DateTime.Now >= nextScheduleUpdate)
                {
                    await RunStep(() => helper.PrepareCheapestPeriods(stoppingToken), "cheapest periods preparation", stoppingToken);
                    await RunStep(() => helper.UpdateChargingSchedule(stoppingToken), "charging schedule update", stoppingToken);
                    nextScheduleUpdate = DateTime.Now + scheduleInterval;
                }
            }

            var elapsed = Stopwatch.GetElapsedTime(startTimer);
            var duration = ControlInterval - elapsed;

            if (duration > TimeSpan.Zero)
            {
                await Task.Delay(duration, stoppingToken);
            }
        }
    }

    // The Anker battery keeps its last setpoint forever, so leave both batteries in a safe state.
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);

        using var serviceScope = _serviceProvider.CreateScope();
        var helper = serviceScope.ServiceProvider.GetRequiredService<IHomeBatteryManagementHelper>();
        await helper.ApplyFallback(_state);
    }

    private async Task RunStep(Func<Task> step, string stepName, CancellationToken stoppingToken)
    {
        try
        {
            await step();
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Home battery {StepName} failed: {Message}", stepName, ex.Message);
        }
    }
}
