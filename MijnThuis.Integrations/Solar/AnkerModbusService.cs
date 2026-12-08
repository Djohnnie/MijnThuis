using Microsoft.Extensions.Configuration;
using System.Net.Http.Json;

namespace MijnThuis.Integrations.Solar;

public interface IAnkerModbusService
{
    Task<AnkerModbusDataSet> GetBulkOverview();

    Task<AnkerBatteryOverview> GetOverview();

    Task<BatteryLevel> GetBatteryLevel();

    Task<AnkerModbusDataSet> GetSettings();

    Task SetSelfConsumption();

    Task SetActivePower(int power);
}

internal class AnkerModbusService : BaseService, IAnkerModbusService
{
    private readonly string _modbusProxyBaseAddress;
    private readonly string _clientSecret;

    public AnkerModbusService(IConfiguration configuration) : base(configuration)
    {
        _modbusProxyBaseAddress = configuration.GetValue<string>("MODBUS_PROXY_BASE_ADDRESS");
        _clientSecret = configuration.GetValue<string>("MODBUS_PROXY_CLIENT_SECRET") ?? string.Empty;
    }

    private HttpClient CreateHttpClient()
    {
        var client = new HttpClient();
        client.BaseAddress = new Uri(_modbusProxyBaseAddress);
        client.DefaultRequestHeaders.Add("X-Client-Secret", _clientSecret);
        return client;
    }

    public async Task<AnkerModbusDataSet> GetBulkOverview()
    {
        using var client = CreateHttpClient();

        return await client.GetFromJsonAsync<AnkerModbusDataSet>("anker/bulk");
    }

    public async Task<AnkerBatteryOverview> GetOverview()
    {
        using var client = CreateHttpClient();

        var data = await client.GetFromJsonAsync<AnkerModbusDataSet>("anker/overview");

        return new AnkerBatteryOverview
        {
            BatteryStatus = data.BatteryStatus,
            CurrentBatteryPower = data.CurrentBatteryPower,
            CurrentAcPower = -data.CurrentActivePower,
            CurrentGridPower = data.CurrentGridPower,
            CurrentLoadPower = data.CurrentLoadPower,
            BatteryLevel = data.BatteryLevel,
            BatteryHealth = data.BatteryHealth,
        };
    }

    public async Task<BatteryLevel> GetBatteryLevel()
    {
        using var client = CreateHttpClient();

        var data = await client.GetFromJsonAsync<AnkerModbusDataSet>("anker/battery");

        return new BatteryLevel
        {
            Level = data.BatteryLevel,
            Health = data.BatteryHealth,
        };
    }

    public async Task<AnkerModbusDataSet> GetSettings()
    {
        using var client = CreateHttpClient();

        return await client.GetFromJsonAsync<AnkerModbusDataSet>("anker/settings");
    }

    public async Task SetSelfConsumption()
    {
        using var client = CreateHttpClient();

        var response = await client.PostAsync("anker/selfConsumption", null);
        await EnsureSuccess(response);
    }

    /// <summary>
    /// Switches the Anker battery to third-party control with a fixed AC power:
    /// positive discharges, negative charges and zero keeps the battery idle.
    /// </summary>
    public async Task SetActivePower(int power)
    {
        using var client = CreateHttpClient();

        var response = await client.PostAsync($"anker/activePower?power={power}", null);
        await EnsureSuccess(response);
    }

    private static async Task EnsureSuccess(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync();
        throw new HttpRequestException($"Modbus proxy returned {(int)response.StatusCode} ({response.StatusCode}): {body}");
    }
}

/// <summary>
/// CurrentBatteryPower is the DC power at the battery cells, CurrentAcPower is the power on the AC port
/// (including conversion losses and standby consumption). Both are positive when charging.
/// </summary>
public class AnkerBatteryOverview
{
    public AnkerBatteryStatus BatteryStatus { get; set; }
    public decimal CurrentBatteryPower { get; set; }
    public decimal CurrentAcPower { get; set; }
    public decimal CurrentGridPower { get; set; }
    public decimal CurrentLoadPower { get; set; }
    public decimal BatteryLevel { get; set; }
    public decimal BatteryHealth { get; set; }
}

/// <summary>
/// Power values follow the SolarEdge conventions used throughout MijnThuis:
/// CurrentBatteryPower is positive when charging, CurrentGridPower is positive when feeding into the grid.
/// </summary>
public record AnkerModbusDataSet
{
    public AnkerPlantStatus PlantStatus { get; init; }
    public AnkerBatteryStatus BatteryStatus { get; init; }
    public decimal CurrentBatteryPower { get; init; }
    public decimal CurrentGridPower { get; init; }
    public decimal CurrentActivePower { get; init; }
    public decimal CurrentLoadPower { get; init; }
    public decimal CurrentThirdPartyPvPower { get; init; }
    public decimal? RechargeablePower { get; init; }
    public decimal? DischargeablePower { get; init; }
    public decimal BatteryLevel { get; init; }
    public decimal BatteryHealth { get; init; }
    public decimal TotalPvGeneration { get; init; }
    public decimal TotalBatteryChargeEnergy { get; init; }
    public decimal TotalBatteryDischargeEnergy { get; init; }
    public decimal TotalLoadConsumptionEnergy { get; init; }
    public decimal TotalPurchasedEnergy { get; init; }
    public decimal TotalFeedInEnergy { get; init; }
    public int NumberOfPcs { get; init; }
    public int NumberOfAvailablePcs { get; init; }
    public DateTimeOffset? SystemTime { get; init; }
    public AnkerWorkMode WorkMode { get; init; }
    public decimal ActivePowerControl { get; init; }
    public bool HasExportLimitation { get; init; }
    public decimal ExportPowerLimitation { get; init; }
    public int ChargeLimitSoc { get; init; }
    public int DischargeLimitSoc { get; init; }
    public int ReserveSoc { get; init; }
    public bool IsBackupReserveEnabled { get; init; }
}

public enum AnkerPlantStatus
{
    OnGrid = 1,
    OffGrid = 2,
    Standby = 3,
    Fault = 4
}

public enum AnkerBatteryStatus
{
    Standby = 0,
    Charging = 1,
    Discharging = 2
}

public enum AnkerWorkMode
{
    SelfConsumption = 0,
    TimeOfUse = 1,
    ThirdPartyControl = 3,
    UserDefined = 4,
    AiMode = 6,
    DynamicPrice = 7
}
