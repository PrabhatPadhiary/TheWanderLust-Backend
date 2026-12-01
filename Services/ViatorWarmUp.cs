#nullable enable
namespace TheWanderLustWebAPI.Services
{
    /// <summary>
    /// Loads Viator's destinations list once the server has started (see
    /// ViatorService.WarmUpAsync). A failure only means the first tours
    /// request loads it instead, as before.
    /// </summary>
    public class ViatorWarmUp : BackgroundService
    {
        private readonly IServiceProvider _services;
        private readonly ILogger<ViatorWarmUp> _logger;

        public ViatorWarmUp(IServiceProvider services, ILogger<ViatorWarmUp> logger)
        {
            _services = services;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try
            {
                // Let the server finish starting up first.
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
                using var scope = _services.CreateScope();
                await scope.ServiceProvider.GetRequiredService<ViatorService>().WarmUpAsync();
            }
            catch (OperationCanceledException)
            {
                // Shutting down.
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Viator warm-up failed; the first tours request will load the destinations.");
            }
        }
    }
}
