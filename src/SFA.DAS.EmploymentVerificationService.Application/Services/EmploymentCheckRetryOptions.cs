namespace SFA.DAS.EmploymentVerificationService.Application.Services;

public sealed class EmploymentCheckRetryOptions(byte maximumRetries, int delayDays)
{
    public const byte DefaultMaximumRetries = 2;
    public const int DefaultDelayDays = 30;

    public byte MaximumRetries { get; } = maximumRetries;
    public int DelayDays { get; } = delayDays < 0
        ? throw new ArgumentOutOfRangeException(nameof(delayDays))
        : delayDays;
}
