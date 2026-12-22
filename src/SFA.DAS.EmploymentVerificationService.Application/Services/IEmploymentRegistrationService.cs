using SFA.DAS.EmploymentVerificationService.Messages.Learner.Commands;

namespace SFA.DAS.EmploymentVerificationService.Application.Services;

public interface IEmploymentRegistrationService
{
    Task ProcessAsync(VerifyEmploymentCommandBase command, CancellationToken cancellationToken);
}
