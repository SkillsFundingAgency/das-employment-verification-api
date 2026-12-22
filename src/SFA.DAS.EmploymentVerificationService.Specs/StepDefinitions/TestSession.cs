using System.Text.Json;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Configuration;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using SFA.DAS.EmploymentVerificationService.Data;
using SFA.DAS.EmploymentVerificationService.Infrastructure.Messaging;
using SFA.DAS.EmploymentVerificationService.Infrastructure.Services;
using SFA.DAS.EmploymentVerificationService.Messages.Learner.Commands;
using SFA.DAS.EmploymentVerificationService.Messages.Learner.Events;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace SFA.DAS.EmploymentVerificationService.Specs.StepDefinitions;

public sealed class TestSession : IAsyncDisposable
{
    private const string CompletionSubscription = "sfa-das-evs-verify-not-employed-completed";
    private static readonly TimeSpan PollTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private ServiceBusClient? bus;
    private ServiceBusSender? sender;
    private ServiceBusReceiver? receiver;
    private long? nextCompletionSequence;

    public WireMockServer Api { get; private set; } = null!;
    public ServiceBusMessagePublisher Publisher { get; private set; } = null!;
    public EmploymentVerificationDbContext DataContext { get; private set; } = null!;
    public Guid? CheckCorrelationId { get; set; }
    public VerifyEmploymentCommandBase Command { get; private set; } = CreateCommand<VerifyNotEmployed>("PV2-4341");

    public void UseVerifyEmployed() => Command = CreateCommand<VerifyEmployed>("PV2-4342");

    private static T CreateCommand<T>(string ticket) where T : VerifyEmploymentCommandBase, new() => new T
    {
        CorrelationId = Guid.NewGuid(),
        ULN = 1234567890,
        EmployerAccountIdentifier = 456,
        ApprenticeshipId = 789,
        Reference = $"{ticket} acceptance scenario",
        StartDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        DurationInDays = 30
    };

    public void Start(IConfiguration configuration)
    {
        var connection = Environment.GetEnvironmentVariable("DasSharedServiceBusConnection")
            ?? configuration["DasSharedServiceBusConnection"];
        if (string.IsNullOrWhiteSpace(connection))
        {
            throw new InvalidOperationException("Set DasSharedServiceBusConnection for the EVS Specs.");
        }

        Api = WireMockServer.Start(port: 5221);
        Api.Given(Request.Create().WithPath("/api/EmploymentCheck/RegisterCheck").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200));

        var topic = MessagingInfrastructureOptions.Read(configuration).TopicName;
        bus = new ServiceBusClient(connection);
        sender = bus.CreateSender(topic);
        receiver = bus.CreateReceiver(topic, CompletionSubscription);
        Publisher = new ServiceBusMessagePublisher(sender);

        var options = new DbContextOptionsBuilder<EmploymentVerificationDbContext>()
            .UseSqlServer(configuration.GetConnectionString("EmploymentVerificationConnectionString"))
            .Options;
        DataContext = new EmploymentVerificationDbContext(options);
    }

    public async Task<T> WaitFor<T>(string expected, Func<CancellationToken, Task<T?>> observe) where T : class
    {
        using var timeout = new CancellationTokenSource(PollTimeout);
        try
        {
            while (true)
            {
                var result = await observe(timeout.Token);
                if (result is not null)
                {
                    return result;
                }

                await Task.Delay(PollInterval, timeout.Token);
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new AssertionException($"Timed out after {PollTimeout.TotalSeconds}s waiting for {expected}. " +
                $"Command correlation ID: {Command.CorrelationId}, check correlation ID: {CheckCorrelationId?.ToString() ?? "unknown"}.");
        }
    }

    public async Task<ServiceBusReceivedMessage?> FindCompletion<T>(CancellationToken cancellationToken)
        where T : EmploymentVerificationEventBase
    {
        // Peek so this run never locks, settles, or removes another scenario's completion.
        const int batchSize = 100;
        while (true)
        {
            var messages = await receiver!.PeekMessagesAsync(batchSize, nextCompletionSequence, cancellationToken);
            foreach (var message in messages)
            {
                nextCompletionSequence = message.SequenceNumber + 1;
                if (message.ApplicationProperties.TryGetValue(ServiceBusMessageHeaders.EnclosedMessageTypes, out var type) &&
                    Equals(type, typeof(T).AssemblyQualifiedName) &&
                    message.Body.ToObjectFromJson<T>()?.CorrelationId == Command.CorrelationId)
                {
                    return message;
                }
            }

            if (messages.Count < batchSize)
            {
                return null;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        Api?.Dispose();
        if (bus is not null)
        {
            await bus.DisposeAsync();
        }
        if (DataContext is not null)
        {
            await DataContext.DisposeAsync();
        }
    }
}
