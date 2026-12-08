using Microsoft.Extensions.Logging;
using SFA.DAS.EmploymentVerificationService.Application.Mapping;
using SFA.DAS.EmploymentVerificationService.Application.Persistence;
using SFA.DAS.EmploymentVerificationService.Messages.Learner.Commands;
using SFA.DAS.EmploymentVerificationService.Models;

namespace SFA.DAS.EmploymentVerificationService.Application.Services;

public sealed class VerifyNotEmployedService(
    IEmploymentCheckRepository repository,
    EmploymentCheckRequestFactory requestFactory,
    IEmploymentCheckClient client,
    EmploymentCheckRetryOptions retryOptions,
    TimeProvider timeProvider,
    ILogger<VerifyNotEmployedService> logger) : IVerifyNotEmployedService
{
    public async Task ProcessAsync(VerifyNotEmployed command, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (await repository.VerificationExists(command.CorrelationId, cancellationToken))
        {
            logger.LogInformation("Existing request ignored for {CorrelationId}", command.CorrelationId);
            return;
        }

        var durationInDays = command.DurationInDays == 0 ? 30 : command.DurationInDays;
        var request = requestFactory.Create(command, Guid.NewGuid(), durationInDays);
        var startDate = DateOnly.FromDateTime(request.StartDate);
        var verification = new LearnerEmploymentVerification
        {
            Detail = new EmploymentVerification
            {
                ExternalCorrelationId = command.CorrelationId,
                StartDate = startDate,
                DurationInDays = durationInDays,
                Reference = command.Reference,
                Type = EmploymentVerificationType.NonEmployment,
                Status = EmploymentVerificationStatus.InProgress
            },
            UniqueLearnerNumber = command.ULN,
            EmployerAccountId = command.EmployerAccountIdentifier,
            ApprenticeshipId = command.ApprenticeshipId,
            LearnerEmploymentChecks =
            [
                new LearnerEmploymentCheck
                {
                    UniqueLearnerNumber = command.ULN,
                    EmployerAccountId = command.EmployerAccountIdentifier,
                    Detail = new EmploymentCheck
                    {
                        CheckCorrelationId = request.CorrelationId,
                        StartDate = startDate,
                        EndDate = DateOnly.FromDateTime(request.EndDate),
                        Reference = request.Reference,
                        RequestTime = request.CreatedOn,
                        Status = request.Status
                    }
                }
            ]
        };

        await repository.SaveVerificationAsync(verification, cancellationToken);
        logger.LogInformation("New request persisted for {CorrelationId}", command.CorrelationId);
        try
        {
            await client.SendAsync(request, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Use diagnostic codes and types instead of response bodies or arbitrary exception messages.
            var reason = exception switch
            {
                HttpRequestException { StatusCode: { } status } => $"Registration failed (HTTP {(int)status})",
                HttpRequestException httpException => $"Registration failed ({httpException.HttpRequestError})",
                _ => $"Registration failed ({exception.GetType().Name})"
            };
            var now = timeProvider.GetUtcNow().UtcDateTime;
            var recorded = await repository.TryRecordCheckFailureAsync(request.CorrelationId, reason, now,
                now.AddDays(retryOptions.DelayDays), retryOptions.MaximumRetries, cancellationToken);
            logger.LogWarning("Registration failure for check {CheckCorrelationId}. Reason {FailureReason}. Applied {Applied}",
                request.CorrelationId, reason, recorded);
            return;
        }

        logger.LogInformation("Employment Check API submission completed for {CorrelationId}", command.CorrelationId);
    }
}
