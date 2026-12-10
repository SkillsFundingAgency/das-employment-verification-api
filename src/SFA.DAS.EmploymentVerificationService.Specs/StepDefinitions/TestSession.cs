using System.Text.Json;
using Azure.Identity;
using Azure.Messaging.ServiceBus;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using SFA.DAS.EmploymentVerificationService.Application.Services;
using SFA.DAS.EmploymentVerificationService.Data;
using SFA.DAS.EmploymentVerificationService.Infrastructure.Clients;
using SFA.DAS.EmploymentVerificationService.Infrastructure.Messaging;
using SFA.DAS.EmploymentVerificationService.Infrastructure.Services;
using SFA.DAS.EmploymentVerificationService.Messages.Learner.Commands;
using SFA.DAS.EmploymentVerificationService.Messages.Learner.Events;
using SFA.DAS.EmploymentVerificationService.Models;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace SFA.DAS.EmploymentVerificationService.Specs.StepDefinitions;

public sealed class TestSession : IAsyncDisposable
{
    private const string CompletionSubscription = "sfa-das-evs-verify-not-employed-completed";
    private const string RegistrationPath = "/api/EmploymentCheck/RegisterCheck";
    private static readonly TimeSpan PollTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private ServiceBusClient? bus;
    private ServiceBusReceiver? receiver;
    private readonly Dictionary<Type, long> nextOutcomeSequences = [];
    private readonly TimeProvider clock = TimeProvider.System;
    private DbContextOptions<EmploymentVerificationDbContext> databaseOptions = null!;
    private ServiceBusMessagePublisher retryPublisher = null!;

    public WireMockServer Api { get; private set; } = null!;
    public ServiceBusMessagePublisher Publisher { get; private set; } = null!;
    public EmploymentVerificationDbContext DataContext { get; private set; } = null!;
    public EmploymentCheckRetryOptions RetryOptions { get; private set; } = null!;
    public Guid? CheckCorrelationId { get; set; }
    public VerifyNotEmployed Command { get; } = new()
    {
        CorrelationId = Guid.NewGuid(),
        ULN = 1234567890,
        EmployerAccountIdentifier = 456,
        ApprenticeshipId = 789,
        Reference = "PV2-4341 acceptance scenario",
        StartDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        DurationInDays = 30
    };

    public void Start(IConfiguration configuration)
    {
        if (!configuration.GetValue<bool>("EvsSpecsUseIsolatedInfrastructure"))
        {
            Assert.Ignore("Set EvsSpecsUseIsolatedInfrastructure=true after confirming dedicated Service Bus routing and SQL.");
        }

        var connection = Required(configuration, "DasSharedServiceBusConnection");
        var topic = Required(configuration, "DasSharedServiceBusTopicName");
        var outputTopic = configuration["VerifyNotEmployedCompletedTopicName"] ?? topic;
        var outcomeSubscription = configuration["EvsSpecsOutcomeSubscription"] ?? CompletionSubscription;
        Required(configuration, "EvsQueueName");
        Required(configuration, "EvsSubscriptionName");
        var sql = Required(configuration, "ConnectionStrings:EmploymentVerificationConnectionString");
        ValidateDatabase(sql);
        RetryOptions = new EmploymentCheckRetryOptions(
            configuration.GetValue("EmploymentCheckRetry:MaximumRetries", EmploymentCheckRetryOptions.DefaultMaximumRetries),
            configuration.GetValue("EmploymentCheckRetry:DelayDays", EmploymentCheckRetryOptions.DefaultDelayDays));
        databaseOptions = new DbContextOptionsBuilder<EmploymentVerificationDbContext>().UseSqlServer(sql).Options;

        Api = WireMockServer.Start(port: 5221);
        SetRegistrationResponses(200);

        bus = new ServiceBusClient(connection);
        Publisher = new ServiceBusMessagePublisher(bus.CreateSender(topic));
        receiver = bus.CreateReceiver(outputTopic, outcomeSubscription);
        retryPublisher = new ServiceBusMessagePublisher(bus.CreateSender(outputTopic));
        DataContext = new EmploymentVerificationDbContext(databaseOptions);
    }

    public async Task RunRetryAsync(CancellationToken cancellationToken = default, bool expectDueVerification = true)
    {
        await using var database = new EmploymentVerificationDbContext(databaseOptions);
        var repository = new EmploymentCheckRepository(database);
        var due = await repository.GetDueRetriesAsync(clock.GetUtcNow().UtcDateTime, RetryOptions.MaximumRetries, 2, cancellationToken);
        var expected = expectDueVerification ? new[] { Command.CorrelationId } : Array.Empty<Guid>();
        Assert.That(due.Select(candidate => candidate.ExternalCorrelationId), Is.EqualTo(expected),
            "The isolated database must contain exactly the expected scenario-owned retry candidates.");

        using var http = new HttpClient();
        using var host = new HostBuilder().UseEnvironment(Environments.Development).Build();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["EmploymentCheckApiUrl"] = Api.Urls[0].TrimEnd('/') + RegistrationPath
        }).Build();
        var client = new EmploymentCheckClient(http, configuration, host.Services.GetRequiredService<IHostEnvironment>(),
            NullLogger<EmploymentCheckClient>.Instance, new DefaultAzureCredential());
        var service = new RetryEmploymentChecksService(repository, client, retryPublisher, RetryOptions, clock,
            NullLogger<RetryEmploymentChecksService>.Instance);
        await service.ProcessAsync(1, cancellationToken);
    }

    public IQueryable<LearnerEmploymentVerification> VerificationQuery() =>
        DataContext.LearnerEmploymentVerifications.AsNoTracking()
            .Include(verification => verification.Detail)
            .Include(verification => verification.LearnerEmploymentChecks.OrderBy(check => check.Id)).ThenInclude(check => check.Detail)
            .Where(verification => verification.Detail.ExternalCorrelationId == Command.CorrelationId);

    public async Task MakeRetryDueAsync(CancellationToken cancellationToken = default)
    {
        await using var transaction = await DataContext.Database.BeginTransactionAsync(cancellationToken);
        var due = clock.GetUtcNow().UtcDateTime.AddSeconds(-1);
        var updated = await DataContext.Set<EmploymentVerification>()
            .Where(verification => verification.ExternalCorrelationId == Command.CorrelationId
                && verification.Status == EmploymentVerificationStatus.AwaitingRetry)
            .ExecuteUpdateAsync(setters => setters.SetProperty(verification => verification.NextRetryTime, (DateTime?)due), cancellationToken);
        Assert.That(updated, Is.EqualTo(1), "Exactly one scenario-owned AwaitingRetry verification must be updated.");
        await transaction.CommitAsync(cancellationToken);
    }

    public void SetRegistrationResponses(params int[] statusCodes) => SetRegistrationResponses(Api, statusCodes);

    internal static void SetRegistrationResponses(WireMockServer api, params int[] statusCodes)
    {
        ArgumentOutOfRangeException.ThrowIfZero(statusCodes.Length);
        api.ResetMappings();
        var sequence = Guid.NewGuid().ToString();
        for (var index = 0; index < statusCodes.Length; index++)
        {
            var mapping = api.Given(Request.Create().WithPath(RegistrationPath).UsingPost()).InScenario(sequence);
            if (index > 0)
            {
                mapping.WhenStateIs(index.ToString());
            }
            if (index + 1 < statusCodes.Length)
            {
                mapping.WillSetStateTo((index + 1).ToString());
            }
            mapping.RespondWith(Response.Create().WithStatusCode(statusCodes[index]));
        }
    }

    public IReadOnlyList<(Guid CheckCorrelationId, JsonElement Body, int StatusCode)> RegistrationPosts() => RegistrationPosts(Api);

    internal static IReadOnlyList<(Guid CheckCorrelationId, JsonElement Body, int StatusCode)> RegistrationPosts(WireMockServer api)
    {
        var posts = new List<(Guid, JsonElement, int)>();
        foreach (var entry in api.LogEntries)
        {
            if (entry.RequestMessage is not { Path: RegistrationPath, Method: "POST", Body: { } body }
                || entry.ResponseMessage?.StatusCode is not { } status)
            {
                continue;
            }

            using var document = JsonDocument.Parse(body);
            posts.Add((document.RootElement.GetProperty("correlationId").GetGuid(),
                document.RootElement.Clone(), Convert.ToInt32(status)));
        }
        return posts;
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

    public Task<ServiceBusReceivedMessage?> FindCompletion(CancellationToken cancellationToken) =>
        FindOutcome<VerifyNotEmployedCompleted>(cancellationToken);

    public Task<ServiceBusReceivedMessage?> FindFailure(CancellationToken cancellationToken) =>
        FindOutcome<VerifyNotEmployedFailed>(cancellationToken);

    private async Task<ServiceBusReceivedMessage?> FindOutcome<T>(CancellationToken cancellationToken)
        where T : EmploymentVerificationEventBase
    {
        // Peek so this run never locks, settles, or removes another scenario's completion.
        const int batchSize = 100;
        while (true)
        {
            var fromSequence = nextOutcomeSequences.TryGetValue(typeof(T), out var nextSequence) ? (long?)nextSequence : null;
            var messages = await receiver!.PeekMessagesAsync(batchSize, fromSequence, cancellationToken);
            foreach (var message in messages)
            {
                nextOutcomeSequences[typeof(T)] = message.SequenceNumber + 1;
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

    private static string Required(IConfiguration configuration, string key) =>
        configuration[key] is { } value && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new InvalidOperationException($"Set {key} for isolated EVS Specs.");

    private static void ValidateDatabase(string sql)
    {
        string catalog;
        try
        {
            catalog = new SqlConnectionStringBuilder(sql).InitialCatalog;
        }
        catch (ArgumentException)
        {
            throw new InvalidOperationException("The EVS Specs SQL connection is invalid.");
        }

        if (string.IsNullOrWhiteSpace(catalog) || new[] { "master", "model", "msdb", "tempdb" }
            .Contains(catalog, StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The EVS Specs SQL connection must name a dedicated test database.");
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
