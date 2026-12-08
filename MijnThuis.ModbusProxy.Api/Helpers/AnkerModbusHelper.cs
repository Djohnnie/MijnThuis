using Djohnnie.AnkerSolix.ModBus.TCP;
using Djohnnie.AnkerSolix.ModBus.TCP.Enums;
using Djohnnie.AnkerSolix.ModBus.TCP.Model;
using Microsoft.Extensions.Caching.Memory;
using MijnThuis.ModbusProxy.Api.Models;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace MijnThuis.ModbusProxy.Api.Helpers;

public interface IAnkerModbusHelper
{
    Task<AnkerModbusDataSet> GetBulkDataSet();

    Task<AnkerModbusDataSet> GetOverview();

    Task<AnkerModbusDataSet> GetBatteryLevel();

    Task<AnkerModbusDataSet> GetSettings();

    Task SetSelfConsumption();

    Task SetActivePower(int powerW);
}

public class AnkerModbusHelper : IAnkerModbusHelper
{
    private readonly SemaphoreSlim _semaphoreSlim = new(1, 1);
    private readonly IConfiguration _configuration;
    private readonly IMemoryCache _memoryCache;
    private readonly ILogger<AnkerModbusHelper> _logger;

    private AnkerSolixClient? _ankerClient;

    private bool IsConnected => _ankerClient?.IsConnected ?? false;

    public AnkerModbusHelper(
        IConfiguration configuration,
        IMemoryCache memoryCache,
        ILogger<AnkerModbusHelper> logger)
    {
        _configuration = configuration;
        _memoryCache = memoryCache;
        _logger = logger;
    }

    private async Task<AnkerSolixClient> Connect()
    {
        if (!IsConnected)
        {
            var address = _configuration.GetValue<string>("ANKER_MODBUS_ADDRESS")!;
            var port = _configuration.GetValue<int?>("ANKER_MODBUS_PORT") ?? 502;
            var unitId = _configuration.GetValue<byte?>("ANKER_MODBUS_UNIT_ID") ?? 1;

            await DisposeClient();

            _ankerClient = new AnkerSolixClient(address, port, unitId);
            await _ankerClient.ConnectAsync();
        }

        return _ankerClient!;
    }

    public async Task<AnkerModbusDataSet> GetBulkDataSet()
    {
        return await GetCachedValue("ANKER_MODBUS_BULK_DATA", () => ReadWithLock("bulk", async client =>
        {
            var information = EnsureValid(await client.GetPlantInformationAsync());
            var control = EnsureValid(await client.GetPlantControlAsync());
            var settings = EnsureValid(await client.GetPlantSettingsAsync());

            return MapSettings(MapControl(MapInformation(new AnkerModbusDataSet(), information), control), settings);
        }), absoluteExpirationInSeconds: 15);
    }

    public async Task<AnkerModbusDataSet> GetOverview()
    {
        return await GetCachedValue("ANKER_MODBUS_OVERVIEW", () => ReadWithLock("overview", async client =>
        {
            var information = EnsureValid(await client.GetPlantInformationAsync());

            return MapInformation(new AnkerModbusDataSet(), information);
        }), absoluteExpirationInSeconds: 5);
    }

    public async Task<AnkerModbusDataSet> GetBatteryLevel()
    {
        return await GetCachedValue("ANKER_MODBUS_BATTERY_LEVEL", () => ReadWithLock("battery level", async client =>
        {
            var information = EnsureValid(await client.GetPlantInformationAsync());
            var settings = EnsureValid(await client.GetPlantSettingsAsync());

            return MapSettings(MapInformation(new AnkerModbusDataSet(), information), settings);
        }), absoluteExpirationInSeconds: 60);
    }

    public async Task<AnkerModbusDataSet> GetSettings()
    {
        return await GetCachedValue("ANKER_MODBUS_SETTINGS", () => ReadWithLock("settings", async client =>
        {
            var control = EnsureValid(await client.GetPlantControlAsync());
            var settings = EnsureValid(await client.GetPlantSettingsAsync());

            return MapSettings(MapControl(new AnkerModbusDataSet(), control), settings);
        }), absoluteExpirationInSeconds: 60);
    }

    public async Task SetSelfConsumption()
    {
        await WriteWithLock("self-consumption", async client =>
        {
            await client.SetWorkModeAsync(WorkMode.SelfConsumption);
        });
    }

    // Positive power discharges the battery to the grid port, negative power charges it from the grid port.
    public async Task SetActivePower(int powerW)
    {
        await WriteWithLock($"active power {powerW}W", async client =>
        {
            var control = await client.GetPlantControlAsync();
            if (control.WorkMode != WorkMode.ThirdPartyControl)
            {
                await client.SetWorkModeAsync(WorkMode.ThirdPartyControl);
            }

            await client.SetActivePowerControlAsync(powerW);
        });
    }

    private async Task WriteWithLock(string description, Func<AnkerSolixClient, Task> write)
    {
        if (string.IsNullOrWhiteSpace(_configuration.GetValue<string>("ANKER_MODBUS_ADDRESS")))
        {
            throw new InvalidOperationException("ANKER_MODBUS_ADDRESS is not configured.");
        }

        try
        {
            await _semaphoreSlim.WaitAsync();

            await RetryOnFailure(async () =>
            {
                var startTimeStamp = Stopwatch.GetTimestamp();

                var client = await Connect();
                await write(client);

                var stopTimeStamp = Stopwatch.GetTimestamp();
                _logger.LogInformation("[{Timestamp}] Anker Modbus {Description} written in {ElapsedTime}ms", TimestampNow, description, (stopTimeStamp - startTimeStamp) / (Stopwatch.Frequency / 1000));

                return true;
            }, maxRetries: 3, delayMilliseconds: 500);
        }
        finally
        {
            _semaphoreSlim.Release();
            _memoryCache.Remove("ANKER_MODBUS_BULK_DATA");
            _memoryCache.Remove("ANKER_MODBUS_SETTINGS");
        }
    }

    private static AnkerModbusDataSet MapInformation(AnkerModbusDataSet dataSet, PlantInformation information)
    {
        return dataSet with
        {
            PlantStatus = information.PlantStatus ?? PlantStatus.Standby,
            BatteryStatus = information.BatteryStatus ?? BatteryStatus.Standby,
            CurrentBatteryPower = -(information.BatteryPowerW ?? 0),
            CurrentGridPower = -(information.GridPowerW ?? 0),
            CurrentActivePower = information.ActivePowerW ?? 0,
            CurrentLoadPower = information.LoadPowerW ?? 0,
            CurrentThirdPartyPvPower = information.ThirdPartyPvPowerW ?? 0,
            RechargeablePower = information.RechargeablePowerW ?? 0,
            DischargeablePower = information.DischargeablePowerW ?? 0,
            BatteryLevel = information.StateOfChargePct ?? 0,
            BatteryHealth = information.StateOfHealthPct ?? 0,
            TotalPvGeneration = ToDecimal(information.TotalPvGenerationKwh),
            TotalBatteryChargeEnergy = ToDecimal(information.TotalBatteryChargeEnergyKwh),
            TotalBatteryDischargeEnergy = ToDecimal(information.TotalBatteryDischargeEnergyKwh),
            TotalLoadConsumptionEnergy = ToDecimal(information.TotalLoadConsumptionEnergyKwh),
            TotalPurchasedEnergy = ToDecimal(information.TotalPurchasedEnergyKwh),
            TotalFeedInEnergy = ToDecimal(information.TotalFeedInEnergyKwh),
            NumberOfPcs = information.NumberOfPcs ?? 0,
            NumberOfAvailablePcs = information.NumberOfAvailablePcs ?? 0,
        };
    }

    private static AnkerModbusDataSet MapControl(AnkerModbusDataSet dataSet, PlantControl control)
    {
        var hasExportLimitation = control.ExportPowerLimitation == EnableState.Enabled;

        return dataSet with
        {
            SystemTime = control.SystemTime,
            WorkMode = control.WorkMode ?? WorkMode.SelfConsumption,
            ActivePowerControl = control.ActivePowerControlW ?? 0,
            HasExportLimitation = hasExportLimitation,
            ExportPowerLimitation = hasExportLimitation ? control.ExportPowerLimitW ?? 0 : 0M,
        };
    }

    private static AnkerModbusDataSet MapSettings(AnkerModbusDataSet dataSet, PlantSettings settings)
    {
        return dataSet with
        {
            ChargeLimitSoc = settings.ChargeLimitSocPct ?? 0,
            DischargeLimitSoc = settings.DischargeLimitSocPct ?? 0,
            ReserveSoc = settings.ReserveSocPct ?? 0,
            IsBackupReserveEnabled = settings.BackupReserve == EnableState.Enabled,
        };
    }

    private static PlantInformation EnsureValid(PlantInformation information)
    {
        if (information.StateOfChargePct is null || information.BatteryPowerW is null || information.ActivePowerW is null)
        {
            throw new InvalidOperationException("Anker SOLIX plant information could not be read.");
        }

        return information;
    }

    private static PlantControl EnsureValid(PlantControl control)
    {
        if (control.WorkMode is null)
        {
            throw new InvalidOperationException("Anker SOLIX plant control could not be read.");
        }

        return control;
    }

    private static PlantSettings EnsureValid(PlantSettings settings)
    {
        if (settings.ChargeLimitSocPct is null && settings.DischargeLimitSocPct is null && settings.ReserveSocPct is null)
        {
            throw new InvalidOperationException("Anker SOLIX plant settings could not be read.");
        }

        return settings;
    }

    private static decimal ToDecimal(double? value)
    {
        return Math.Round(Convert.ToDecimal(value ?? 0d), 1);
    }

    private async Task<AnkerModbusDataSet> ReadWithLock(string description, Func<AnkerSolixClient, Task<AnkerModbusDataSet>> read)
    {
        if (string.IsNullOrWhiteSpace(_configuration.GetValue<string>("ANKER_MODBUS_ADDRESS")))
        {
            throw new InvalidOperationException("ANKER_MODBUS_ADDRESS is not configured.");
        }

        try
        {
            await _semaphoreSlim.WaitAsync();

            return await RetryOnFailure(async () =>
            {
                var startTimeStamp = Stopwatch.GetTimestamp();

                var client = await Connect();
                var result = await read(client);

                var stopTimeStamp = Stopwatch.GetTimestamp();
                _logger.LogInformation("[{Timestamp}] Anker Modbus {Description} data retrieved in {ElapsedTime}ms", TimestampNow, description, (stopTimeStamp - startTimeStamp) / (Stopwatch.Frequency / 1000));

                return result;
            }, maxRetries: 3, delayMilliseconds: 500);
        }
        finally
        {
            _semaphoreSlim.Release();
        }
    }

    private async Task<TResult> RetryOnFailure<TResult>(Func<Task<TResult>> action, int maxRetries = 5, int delayMilliseconds = 500, [CallerMemberName] string caller = "")
    {
        var retries = 0;

        while (true)
        {
            try
            {
                return await action();
            }
            catch (Exception ex)
            {
                retries++;
                await DisposeClient();
                _logger.LogError(ex, "ANKER MODBUS FAILURE @ {Caller}: {Message}", caller, ex.Message);

                if (retries >= maxRetries)
                {
                    throw;
                }

                await Task.Delay(Random.Shared.Next(200, delayMilliseconds));
            }
        }
    }

    private async Task DisposeClient()
    {
        if (_ankerClient is not null)
        {
            await _ankerClient.DisposeAsync();
            _ankerClient = null;
        }
    }

    private async Task<T> GetCachedValue<T>(string key, Func<Task<T>> valueFactory, int absoluteExpirationInSeconds)
    {
        var value = await _memoryCache.GetOrCreateAsync(key, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(absoluteExpirationInSeconds);
            return await valueFactory();
        });

        return value!;
    }

    private static string TimestampNow => DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
}
