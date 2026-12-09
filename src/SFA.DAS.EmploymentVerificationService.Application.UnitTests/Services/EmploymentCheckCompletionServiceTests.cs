using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using SFA.DAS.EmploymentVerificationService.Application.Models;
using SFA.DAS.EmploymentVerificationService.Application.Persistence;
using SFA.DAS.EmploymentVerificationService.Application.Services;
using SFA.DAS.EmploymentVerificationService.Messages.Learner.Events;
using SFA.DAS.EmploymentVerificationService.Models;

namespace SFA.DAS.EmploymentVerificationService.Application.UnitTests.Services;

[TestFixture]
public class EmploymentCheckCompletionServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 29, 12, 34, 56, TimeSpan.Zero);
    private const int DelayDays = 4;
    private const byte MaximumRetries = 2;
    private Mock<IEmploymentCheckRepository> repository = null!;
    private Mock<IMessagePublisher> publisher = null!;
    private EmploymentCheckCompletionService service = null!;
    private LearnerEmploymentVerification verification = null!;
    private EmploymentCheckResult result = null!;

    [SetUp]
    public void SetUp()
    {
        repository = new Mock<IEmploymentCheckRepository>(MockBehavior.Strict);
        publisher = new Mock<IMessagePublisher>(MockBehavior.Strict);
        var clock = new Mock<TimeProvider>();
        clock.Setup(x => x.GetUtcNow()).Returns(Now);
        service = new EmploymentCheckCompletionService(repository.Object, publisher.Object, clock.Object,
            new EmploymentCheckRetryOptions(MaximumRetries, DelayDays), NullLogger<EmploymentCheckCompletionService>.Instance);
        verification = new LearnerEmploymentVerification
        {
            Detail = new EmploymentVerification { ExternalCorrelationId = Guid.NewGuid() },
            UniqueLearnerNumber = 1234567890,
            EmployerAccountId = 456,
            ApprenticeshipId = 789
        };
        result = new EmploymentCheckResult(Guid.NewGuid(), false, Now.UtcDateTime.AddHours(-1), null);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ProcessAsync_RecordsCurrentUtcTimeAndPublishesUsingOriginalCorrelation(bool employed)
    {
        using var source = new CancellationTokenSource();
        var token = source.Token;
        result = result with { EmploymentResult = employed };
        repository.Setup(x => x.TryRecordCheckSuccessAsync(result.CorrelationId, employed, Now.UtcDateTime, token)).ReturnsAsync(true);
        repository.Setup(x => x.GetVerificationForCheckAsync(result.CorrelationId, token)).ReturnsAsync(verification);
        publisher.Setup(x => x.PublishAsync(It.Is<VerifyNotEmployedCompleted>(message =>
            message.CorrelationId == verification.Detail.ExternalCorrelationId &&
            message.CorrelationId != result.CorrelationId &&
            message.ULN == verification.UniqueLearnerNumber &&
            message.ApprenticeshipId == verification.ApprenticeshipId &&
            message.EmployerAccountIdentifier == verification.EmployerAccountId &&
            message.NotEmployed == !employed), token, true)).Returns(Task.CompletedTask);

        await service.ProcessAsync(result, token);

        repository.VerifyAll();
        publisher.VerifyAll();
    }

    [Test]
    public async Task ProcessAsync_AwaitsPersistenceBeforePublishing()
    {
        var saved = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        repository.Setup(x => x.TryRecordCheckSuccessAsync(result.CorrelationId, false, Now.UtcDateTime, default)).Returns(saved.Task);
        repository.Setup(x => x.GetVerificationForCheckAsync(result.CorrelationId, default)).ReturnsAsync(verification);
        publisher.Setup(x => x.PublishAsync(It.IsAny<VerifyNotEmployedCompleted>(), default, true)).Returns(Task.CompletedTask);

        var processing = service.ProcessAsync(result, default);
        publisher.VerifyNoOtherCalls();
        saved.SetResult(true);
        await processing;
        publisher.VerifyAll();
    }

    [Test]
    public async Task ProcessAsync_RedeliveryCanPublishAfterTheFirstPublicationFails()
    {
        repository.Setup(x => x.TryRecordCheckSuccessAsync(result.CorrelationId, false, Now.UtcDateTime, default)).ReturnsAsync(true);
        repository.Setup(x => x.GetVerificationForCheckAsync(result.CorrelationId, default)).ReturnsAsync(verification);
        var publishError = new InvalidOperationException("Service Bus unavailable");
        publisher.SetupSequence(x => x.PublishAsync(It.IsAny<VerifyNotEmployedCompleted>(), default, true))
            .ThrowsAsync(publishError)
            .Returns(Task.CompletedTask);

        Assert.That(Assert.ThrowsAsync<InvalidOperationException>(() => service.ProcessAsync(result, default)), Is.SameAs(publishError));
        await service.ProcessAsync(result, default);

        publisher.Verify(x => x.PublishAsync(It.IsAny<VerifyNotEmployedCompleted>(), default, true), Times.Exactly(2));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void ProcessAsync_PropagatesPersistenceFailuresWithoutPublishing(bool successfulResult)
    {
        var failure = new InvalidOperationException("Save failed");
        if (successfulResult)
        {
            repository.Setup(x => x.TryRecordCheckSuccessAsync(result.CorrelationId, false, Now.UtcDateTime, default)).ThrowsAsync(failure);
        }
        else
        {
            result = result with { ErrorType = "EmploymentCheckFailed" };
            repository.Setup(x => x.TryRecordCheckFailureAsync(result.CorrelationId, result.ErrorType, Now.UtcDateTime,
                Now.UtcDateTime.AddDays(DelayDays), MaximumRetries, default)).ThrowsAsync(failure);
        }

        Assert.That(Assert.ThrowsAsync<InvalidOperationException>(() => service.ProcessAsync(result, default)), Is.SameAs(failure));
        publisher.VerifyNoOtherCalls();
    }

    [Test]
    public async Task ProcessAsync_DoesNotPublishUnmatchedOrStaleSuccess()
    {
        repository.Setup(x => x.TryRecordCheckSuccessAsync(result.CorrelationId, false, Now.UtcDateTime, default)).ReturnsAsync(false);

        await service.ProcessAsync(result, default);

        repository.VerifyAll();
        publisher.VerifyNoOtherCalls();
    }

    [TestCase(null, null, true)]
    [TestCase(true, "EmploymentCheckFailed", true)]
    [TestCase(false, "EmploymentCheckFailed", false)]
    [TestCase(true, " ", true)]
    public async Task ProcessAsync_PassesFailureAndRetryScheduleToRepositoryWithoutPublishing(bool? employed, string? errorType, bool recorded)
    {
        result = result with { EmploymentResult = employed, ErrorType = errorType };
        var reason = string.IsNullOrWhiteSpace(errorType) ? "Missing or invalid employment check result" : errorType;
        repository.Setup(x => x.TryRecordCheckFailureAsync(result.CorrelationId, reason, Now.UtcDateTime,
            Now.UtcDateTime.AddDays(DelayDays), MaximumRetries, default)).ReturnsAsync(recorded);
        repository.Setup(x => x.GetTerminalFailureForCheckAsync(result.CorrelationId, default))
            .ReturnsAsync((VerifyNotEmployedFailed?)null);

        await service.ProcessAsync(result, default);

        repository.VerifyAll();
        publisher.VerifyNoOtherCalls();
    }

    [Test]
    public async Task ProcessAsync_PublishesPersistedTerminalFailureAndReplaysItOnRedelivery()
    {
        result = result with { ErrorType = "EmploymentCheckFailed" };
        var saved = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        repository.SetupSequence(x => x.TryRecordCheckFailureAsync(result.CorrelationId, result.ErrorType, Now.UtcDateTime,
            Now.UtcDateTime.AddDays(DelayDays), MaximumRetries, default)).Returns(saved.Task).ReturnsAsync(false);
        var failure = new VerifyNotEmployedFailed
        {
            CorrelationId = verification.Detail.ExternalCorrelationId,
            ULN = verification.UniqueLearnerNumber,
            ApprenticeshipId = verification.ApprenticeshipId,
            EmployerAccountIdentifier = verification.EmployerAccountId,
            FailureReason = "Stored terminal failure"
        };
        repository.Setup(x => x.GetTerminalFailureForCheckAsync(result.CorrelationId, default)).ReturnsAsync(failure);
        var publishError = new InvalidOperationException("Service Bus unavailable");
        publisher.SetupSequence(x => x.PublishAsync(failure, default, true))
            .ThrowsAsync(publishError).Returns(Task.CompletedTask);

        var processing = service.ProcessAsync(result, default);
        publisher.VerifyNoOtherCalls();
        saved.SetResult(true);
        Assert.That(Assert.ThrowsAsync<InvalidOperationException>(async () => await processing), Is.SameAs(publishError));
        await service.ProcessAsync(result, default);

        publisher.Verify(x => x.PublishAsync(failure, default, true), Times.Exactly(2));
        publisher.VerifyNoOtherCalls();
    }

    [Test]
    public void ProcessAsync_DoesNotStartWhenAlreadyCancelled()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        Assert.ThrowsAsync<OperationCanceledException>(() => service.ProcessAsync(result, source.Token));
        repository.VerifyNoOtherCalls();
        publisher.VerifyNoOtherCalls();
    }
}
