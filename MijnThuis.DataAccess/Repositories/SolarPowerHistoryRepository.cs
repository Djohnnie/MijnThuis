using Microsoft.EntityFrameworkCore;

namespace MijnThuis.DataAccess.Repositories;

public interface ISolarPowerHistoryRepository
{
    Task<decimal> GetAverageDailyConsumption(DateTime from, DateTime to, CancellationToken cancellationToken = default);

    Task<List<ConsumptionPerFifteenMinutes>> GetAverageEnergyConsumption(DateTime date, CancellationToken cancellationToken = default);
}

internal class SolarPowerHistoryRepository : ISolarPowerHistoryRepository
{
    private readonly MijnThuisDbContext _dbContext;

    public SolarPowerHistoryRepository(MijnThuisDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task<decimal> GetAverageDailyConsumption(DateTime from, DateTime to, CancellationToken cancellationToken = default)
    {
        return await _dbContext.SolarEnergyHistory
            .Where(x => x.Date >= from && x.Date <= to)
            .GroupBy(x => x.Date.Date)
            .Select(x => new
            {
                Date = x.Key,
                Consumption = x.Sum(y => y.Consumption)
            }).AverageAsync(x => x.Consumption, cancellationToken);
    }

    public async Task<List<ConsumptionPerFifteenMinutes>> GetAverageEnergyConsumption(DateTime date, CancellationToken cancellationToken = default)
    {
        // Anchor the window on the most recent available data so an outage of the
        // history source does not leave the consumption profile empty.
        var latestDate = await _dbContext.SolarEnergyHistory
            .Where(x => x.Date <= date.AddDays(1))
            .MaxAsync(x => (DateTime?)x.Date, cancellationToken);

        if (latestDate is null)
        {
            return new List<ConsumptionPerFifteenMinutes>();
        }

        var aMonthAgo = (latestDate.Value < date ? latestDate.Value : date).AddMonths(-1);

        var solarEnergy = await _dbContext.SolarEnergyHistory
            .AsNoTracking()
            .Where(x => x.Date >= aMonthAgo)
            .Select(x => new { x.Date, x.Consumption })
            .ToListAsync(cancellationToken);

        // The AC-coupled Anker battery sits behind the SolarEdge meter: its charging is counted as
        // consumption and its discharging hides consumption, so both are corrected per quarter-hour.
        var ankerEnergy = (await _dbContext.AnkerEnergyHistory
            .AsNoTracking()
            .Where(x => x.Date >= aMonthAgo)
            .Select(x => new { x.Date, x.ChargeEnergy, x.DischargeEnergy })
            .ToListAsync(cancellationToken))
            .GroupBy(x => x.Date)
            .ToDictionary(x => x.Key, x => (ChargeEnergy: x.Sum(y => y.ChargeEnergy), DischargeEnergy: x.Sum(y => y.DischargeEnergy)));

        return solarEnergy
            .Select(x => new
            {
                x.Date,
                Consumption = ankerEnergy.TryGetValue(x.Date, out var anker)
                    ? Math.Max(0M, x.Consumption - anker.ChargeEnergy + anker.DischargeEnergy)
                    : x.Consumption
            })
            .GroupBy(x => x.Date.TimeOfDay)
            .OrderBy(x => x.Key)
            .Select(x => new ConsumptionPerFifteenMinutes
            {
                TimeOfDay = x.Key,
                Consumption = (int)Math.Round(x.Average(p => p.Consumption))
            })
            .ToList();
    }
}

public class ConsumptionPerFifteenMinutes
{
    public TimeSpan TimeOfDay { get; set; }
    public int Consumption { get; set; }
}