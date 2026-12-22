using SFA.DAS.EmploymentVerificationService.Application.Services;
using SFA.DAS.EmploymentVerificationService.Messages.Learner.Commands;

namespace SFA.DAS.EmploymentVerificationService.Functions.Processors;

public class VerifyEmployedProcessor(IEmploymentRegistrationService service) : MessageProcessor<VerifyEmployed>
{
    protected override Task ProcessAsync(VerifyEmployed message, CancellationToken cancellationToken) =>
        service.ProcessAsync(message, cancellationToken);
}
