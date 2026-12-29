using Microsoft.AspNetCore.Mvc;
using MijnThuis.ModbusProxy.Api.Helpers;
using MijnThuis.ModbusProxy.Api.Middleware;
using MijnThuis.ModbusProxy.Api.Workers;
using System.Net;
using System.Security.Cryptography.X509Certificates;

var builder = WebApplication.CreateBuilder(args);

var certificateFilename = builder.Configuration.GetValue<string>("CERTIFICATE_FILENAME");
var certificatePassword = builder.Configuration.GetValue<string>("CERTIFICATE_PASSWORD");
var certificate = certificateFilename == null
    ? null
    : X509CertificateLoader.LoadPkcs12FromFile(certificateFilename, certificatePassword);

if (certificate != null)
{
    builder.Services.AddSingleton(certificate);
    builder.Services.AddHostedService<CertificateExpirationWorker>();
}

builder.WebHost.ConfigureKestrel((context, options) =>
{
    var port = context.Configuration.GetValue<int?>("PORT") ?? 8080;

    if (certificate == null)
    {
        options.Listen(IPAddress.Any, port);
    }
    else
    {
        options.Listen(IPAddress.Any, port, listenOption => listenOption.UseHttps(certificate));
    }
});

builder.Services.AddSingleton<IModbusHelper, ModbusHelper>();
builder.Services.AddSingleton<IAnkerModbusHelper, AnkerModbusHelper>();
builder.Services.AddMemoryCache();

var app = builder.Build();

app.UseHttpsRedirection();
app.UseMiddleware<ClientSecretMiddleware>();

app.MapGet("/bulk", async (IModbusHelper modbusHelper) =>
{
    var result = await modbusHelper.GetBulkDataSet();
    return Results.Ok(result);
});

app.MapGet("/overview", async (IModbusHelper modbusHelper) =>
{
    var result = await modbusHelper.GetOverview();
    return Results.Ok(result);
});

app.MapGet("/battery", async (IModbusHelper modbusHelper) =>
{
    var result = await modbusHelper.GetBatteryLevel();
    return Results.Ok(result);
});

app.MapPost("/battery/startCharging", async (IModbusHelper modbusHelper, [FromQuery] int durationInMinutes, [FromQuery] int power) =>
{
    if (durationInMinutes is <= 0 or > 480)
        return Results.BadRequest("durationInMinutes must be between 1 and 480.");

    if (power is <= 0 or > 5000)
        return Results.BadRequest("power must be between 1 and 5000 W.");

    await modbusHelper.StartChargingBattery(TimeSpan.FromMinutes(durationInMinutes), power);
    return Results.Ok();
});

app.MapPost("/battery/stopCharging", async (IModbusHelper modbusHelper) =>
{
    await modbusHelper.StopChargingBattery();
    return Results.Ok();
});

app.MapPost("/battery/hold", async (IModbusHelper modbusHelper, [FromQuery] int durationInMinutes) =>
{
    if (durationInMinutes is <= 0 or > 60)
        return Results.BadRequest("durationInMinutes must be between 1 and 60.");

    await modbusHelper.HoldBattery(TimeSpan.FromMinutes(durationInMinutes));
    return Results.Ok();
});

app.MapGet("/hasExportLimitation", async (IModbusHelper modbusHelper) =>
{
    var result = await modbusHelper.HasExportLimitation();
    return Results.Ok(result);
});

app.MapPost("/setExportLimitation", async (IModbusHelper modbusHelper, [FromQuery] float powerLimit) =>
{
    if (powerLimit is < 0 or > 10000)
        return Results.BadRequest("powerLimit must be between 0 and 10000 W.");

    await modbusHelper.SetExportLimitation(powerLimit);
    return Results.Ok();
});

app.MapPost("/resetExportLimitation", async (IModbusHelper modbusHelper) =>
{
    await modbusHelper.ResetExportLimitation();
    return Results.Ok();
});

var anker = app.MapGroup("/anker");

anker.MapGet("/bulk", async (IAnkerModbusHelper ankerModbusHelper) =>
{
    var result = await ankerModbusHelper.GetBulkDataSet();
    return Results.Ok(result);
});

anker.MapGet("/overview", async (IAnkerModbusHelper ankerModbusHelper) =>
{
    var result = await ankerModbusHelper.GetOverview();
    return Results.Ok(result);
});

anker.MapGet("/battery", async (IAnkerModbusHelper ankerModbusHelper) =>
{
    var result = await ankerModbusHelper.GetBatteryLevel();
    return Results.Ok(result);
});

anker.MapGet("/settings", async (IAnkerModbusHelper ankerModbusHelper) =>
{
    var result = await ankerModbusHelper.GetSettings();
    return Results.Ok(result);
});

anker.MapPost("/selfConsumption", async (IAnkerModbusHelper ankerModbusHelper) =>
{
    await ankerModbusHelper.SetSelfConsumption();
    return Results.Ok();
});

anker.MapPost("/activePower", async (IAnkerModbusHelper ankerModbusHelper, [FromQuery] int power) =>
{
    if (power is < -5000 or > 5000)
        return Results.BadRequest("power must be between -5000 and 5000 W (positive discharges, negative charges).");

    await ankerModbusHelper.SetActivePower(power);
    return Results.Ok();
});

app.Run();