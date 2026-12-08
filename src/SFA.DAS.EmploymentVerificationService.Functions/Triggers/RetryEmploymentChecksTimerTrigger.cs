using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SFA.DAS.EmploymentVerificationService.Application.Services;

namespace SFA.DAS.EmploymentVerificationService.Functions.Triggers;

public sealed class RetryEmploymentChecksTimerTrigger(
    RetryEmploymentChecksService retryService,
    IConfiguration configuration,
    ILogger<RetryEmploymentChecksTimerTrigger> logger)
{
    [Function(nameof(RetryEmploymentChecksTimerTrigger))]
    public async Task Run(
        [TimerTrigger("%EmploymentCheckRetrySchedule%")] TimerInfo timer,
        CancellationToken cancellationToken)
    {
        var batchSize = configuration.GetValue("EmploymentCheckRetryBatchSize", 50);
        if (batchSize <= 0)
        {
            throw new InvalidOperationException("EmploymentCheckRetryBatchSize must be a positive integer.");
        }

        logger.LogInformation("Employment check retry timer started with batch size {BatchSize}", batchSize);
        await retryService.ProcessAsync(batchSize, cancellationToken);
        logger.LogInformation("Employment check retry timer completed with batch size {BatchSize}", batchSize);
    }
}
