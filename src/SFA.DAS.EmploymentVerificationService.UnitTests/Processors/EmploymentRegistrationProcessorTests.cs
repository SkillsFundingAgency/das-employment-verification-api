using Moq;
using NUnit.Framework;
using SFA.DAS.EmploymentVerificationService.Application.Services;
using SFA.DAS.EmploymentVerificationService.Functions.Processors;
using SFA.DAS.EmploymentVerificationService.Messages.Learner.Commands;

namespace SFA.DAS.EmploymentVerificationService.UnitTests.Processors;

[TestFixture]
public class EmploymentRegistrationProcessorTests
{
    private Mock<IEmploymentRegistrationService> service = null!;
    private VerifyNotEmployedProcessor processor = null!;

    [SetUp]
    public void SetUp()
    {
        service = new Mock<IEmploymentRegistrationService>(MockBehavior.Strict);
        processor = new VerifyNotEmployedProcessor(service.Object);
    }

    [Test]
    public async Task ProcessAsync_DeserialisesAndForwardsVerifyEmployed()
    {
        var employedProcessor = new VerifyEmployedProcessor(service.Object);
        var command = new VerifyEmployed
        {
            CorrelationId = Guid.NewGuid(),
            ULN = 1234567890L,
            EmployerAccountIdentifier = 456,
            ApprenticeshipId = 789,
            StartDate = new DateTime(2026, 1, 1),
            DurationInDays = 15,
            Reference = "reference"
        };
        using var cancellation = new CancellationTokenSource();
        service.Setup(x => x.ProcessAsync(It.IsAny<VerifyEmployed>(), cancellation.Token))
            .Returns(Task.CompletedTask);

        await employedProcessor.ProcessAsync(BinaryData.FromObjectAsJson(command), cancellation.Token);

        service.Verify(x => x.ProcessAsync(It.Is<VerifyEmployed>(m =>
            m.CorrelationId == command.CorrelationId && m.ULN == command.ULN &&
            m.EmployerAccountIdentifier == command.EmployerAccountIdentifier &&
            m.ApprenticeshipId == command.ApprenticeshipId && m.StartDate == command.StartDate &&
            m.DurationInDays == command.DurationInDays && m.Reference == command.Reference), cancellation.Token), Times.Once);
        service.VerifyNoOtherCalls();
    }

    [TestCase(30, 789L, "reference")]
    [TestCase(0, 789L, null)]
    public async Task ProcessAsync_ForwardsCommandAndCancellationToken(int duration, long apprenticeshipId, string? reference)
    {
        // Arrange
        var command = new VerifyNotEmployed
        {
            CorrelationId = Guid.NewGuid(),
            ULN = 1234567890L,
            EmployerAccountIdentifier = 456,
            ApprenticeshipId = apprenticeshipId,
            StartDate = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc),
            DurationInDays = duration,
            Reference = reference
        };
        using var cancellation = new CancellationTokenSource();
        VerifyEmploymentCommandBase? received = null;
        service.Setup(x => x.ProcessAsync(It.IsAny<VerifyNotEmployed>(), cancellation.Token))
            .Callback<VerifyEmploymentCommandBase, CancellationToken>((message, _) => received = message)
            .Returns(Task.CompletedTask);

        // Act
        await processor.ProcessAsync(BinaryData.FromObjectAsJson(command), cancellation.Token);

        // Assert
        Assert.That(received, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(received!.CorrelationId, Is.EqualTo(command.CorrelationId));
            Assert.That(received.ULN, Is.EqualTo(command.ULN));
            Assert.That(received.EmployerAccountIdentifier, Is.EqualTo(command.EmployerAccountIdentifier));
            Assert.That(received.ApprenticeshipId, Is.EqualTo(apprenticeshipId));
            Assert.That(received.StartDate, Is.EqualTo(command.StartDate));
            Assert.That(received.DurationInDays, Is.EqualTo(duration));
            Assert.That(received.Reference, Is.EqualTo(reference));
        });
        service.Verify(x => x.ProcessAsync(It.IsAny<VerifyNotEmployed>(), cancellation.Token), Times.Once);
        service.VerifyNoOtherCalls();
    }

}
