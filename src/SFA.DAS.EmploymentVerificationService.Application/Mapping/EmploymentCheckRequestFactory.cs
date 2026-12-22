using SFA.DAS.EmploymentVerificationService.Application.Models;
using SFA.DAS.EmploymentVerificationService.Messages.Learner.Commands;
using EmploymentVerificationType = SFA.DAS.EmploymentVerificationService.Models.EmploymentVerificationType;

namespace SFA.DAS.EmploymentVerificationService.Application.Mapping;

public sealed class EmploymentCheckRequestFactory(TimeProvider timeProvider)
{
    public EmploymentCheckRequest Create(VerifyEmploymentCommandBase command, Guid checkCorrelationId, int durationInDays)
    {
        return new EmploymentCheckRequest(
            checkCorrelationId,
            command.ULN,
            command.EmployerAccountIdentifier,
            command.ApprenticeshipId,
            command.Reference,
            command.StartDate,
            command.StartDate.AddDays(durationInDays),
            1,
            (byte)EmploymentCheckStatus.InProgress,
            timeProvider.GetUtcNow().UtcDateTime,
            command switch
            {
                VerifyNotEmployed => EmploymentVerificationType.NonEmployment,
                VerifyEmployed => EmploymentVerificationType.Employment,
                _ => throw new ArgumentException("Unsupported verification command.", nameof(command))
            });
    }
}
