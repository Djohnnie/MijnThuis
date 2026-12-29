using System.Security.Cryptography.X509Certificates;

namespace MijnThuis.ModbusProxy.Api.Workers;

public class CertificateExpirationWorker : BackgroundService
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);

    private readonly X509Certificate2 _certificate;
    private readonly IHostApplicationLifetime _applicationLifetime;
    private readonly ILogger<CertificateExpirationWorker> _logger;

    public CertificateExpirationWorker(
        X509Certificate2 certificate,
        IHostApplicationLifetime applicationLifetime,
        ILogger<CertificateExpirationWorker> logger)
    {
        _certificate = certificate;
        _applicationLifetime = applicationLifetime;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var expiresAt = _certificate.NotAfter.ToUniversalTime();
        _logger.LogInformation("HTTPS certificate expires at {ExpiresAt:u}.", expiresAt);

        // Waiting before the first check prevents a tight restart loop when the certificate has not been renewed yet.
        using var timer = new PeriodicTimer(CheckInterval);

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            if (DateTime.UtcNow >= expiresAt)
            {
                _logger.LogCritical("HTTPS certificate expired at {ExpiresAt:u}, shutting down so the container restarts with the renewed certificate.", expiresAt);
                _applicationLifetime.StopApplication();
                return;
            }
        }
    }
}
