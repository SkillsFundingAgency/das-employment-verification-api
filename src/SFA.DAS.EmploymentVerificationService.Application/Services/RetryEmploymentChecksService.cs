using Microsoft.Extensions.Logging;
using SFA.DAS.EmploymentVerificationService.Application.Models;
using SFA.DAS.EmploymentVerificationService.Application.Persistence;

namespace SFA.DAS.EmploymentVerificationService.Application.Services;

public sealed class RetryEmploymentChecksService(
    IEmploymentCheckRepository repository,
    IEmploymentCheckClient client,
    IMessagePublisher publisher,
    EmploymentCheckRetryOptions retryOptions,
    TimeProvider timeProvider,
    ILogger<RetryEmploymentChecksService> logger)
{
    public async Task ProcessAsync(int batchSize, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        cancellationToken.ThrowIfCancellationRequested();

        var candidates = await repository.GetDueRetriesAsync(timeProvider.GetUtcNow().UtcDateTime,
            retryOptions.MaximumRetries, batchSize, cancellationToken);

        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var request = await repository.TryClaimRetryAsync(candidate.VerificationId, candidate.FailedCheckCorrelationId,
                timeProvider.GetUtcNow().UtcDateTime, retryOptions.MaximumRetries, cancellationToken);

            if (request is not null)
            {
                await RegisterAsync(request, cancellationToken);
            }
        }
    }

    private async Task RegisterAsync(EmploymentCheckRequest request, CancellationToken cancellationToken)
    {
        try
        {
            await client.SendAsync(request, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            var reason = EmploymentCheckRegistrationFailure.Describe(exception);
            var now = timeProvider.GetUtcNow().UtcDateTime;
            if (!await repository.TryRecordCheckFailureAsync(request.CorrelationId, reason, now,
                    now.AddDays(retryOptions.DelayDays), retryOptions.MaximumRetries, cancellationToken))
            {
                throw new InvalidOperationException($"Could not record registration failure for check {request.CorrelationId}.", exception);
            }

            logger.LogWarning("Registration failure for retry check {CheckCorrelationId}. Reason {FailureReason}",
                request.CorrelationId, reason);
            if (await repository.GetTerminalFailureForCheckAsync(request.CorrelationId, cancellationToken) is { } failure)
            {
                await publisher.PublishAsync(failure, cancellationToken);
            }
            return;
        }

        if (!await repository.TryRecordRegistrationAcceptedAsync(request.CorrelationId, cancellationToken))
        {
            // A completion can reach the repository before the HTTP response is processed.
            logger.LogWarning("Registration acceptance was not applied for retry check {CheckCorrelationId}", request.CorrelationId);
        }
    }
}
