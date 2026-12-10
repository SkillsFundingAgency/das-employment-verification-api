# DAS Employment Verification Service (EVS)

<img src="https://avatars.githubusercontent.com/u/9841374?s=200&v=4" align="right" alt="UK Government logo">

<!-- Build status badge placeholder: add the EVS Azure Pipelines build URL when available. -->
[![Jira Project](https://img.shields.io/badge/Jira-Project-blue)](https://skillsfundingagency.atlassian.net/secure/RapidBoard.jspa?rapidView=782&projectKey=PV2)
[![Confluence Project](https://img.shields.io/badge/Confluence-Project-blue)](https://skillsfundingagency.atlassian.net/wiki/spaces/NDL/pages/5300453570/Employment+Verification+Service+V2)
[![License](https://img.shields.io/badge/license-MIT-lightgrey.svg?longCache=true&style=flat-square)](https://opensource.org/licenses/MIT)

EVS processes employment verification requests for Payments v2. It receives commands through Azure Service Bus, registers employment checks with the Employment Check API, stores verification outcomes in SQL Server and publishes completion events.

For general setup, see the [DAS Payments developer onboarding guide](https://skillsfundingagency.atlassian.net/wiki/spaces/NDL/pages/4948754681/DAS+Payments+-+Developer+Onboarding+2025).

## How it works

```text
Consuming service -> Azure Service Bus (bundle-1)
                  -> EVS subscription -> EVS queue -> EVS Azure Function
                  -> EVS SQL database + Employment Check API

Employment Check completion event -> Service Bus -> EVS Function
                                  -> Update SQL -> Publish verification result
```

The incoming message type determines which processor runs.

## Prerequisites

- Visual Studio with Azure development tools, .NET 10 SDK and Azure Functions Core Tools v4.
- SQL Server and SQL Server Data Tools (SSDT) or DACPAC deployment tooling.
- Access to the development Azure Service Bus namespace.
- Azurite or a development Azure Storage account for the Functions host.
- A reachable Employment Check API (or mock for local testing).

Refer to the Payments developer onboarding guide for development tools and access.

## Local setup

From the repository root, build the Functions project and its .NET dependencies:

```powershell
dotnet build src/SFA.DAS.EmploymentVerificationService.Functions -c Release
```

To build the full solution, including the SQL database project, use a Visual Studio Developer PowerShell with SSDT installed:

```powershell
msbuild src/SFA.DAS.EmploymentVerificationService.sln /restore /p:Configuration=Release
```

### 1. Database

Build the EVS SQL database project and publish its DACPAC to your local SQL Server, including post-deployment lookup data. Both the Function and Specs must point to the **same test database** when running acceptance tests.

### 2. Function settings

Configure `src/SFA.DAS.EmploymentVerificationService.Functions/local.settings.json` with your local/development values:

```json
{
  "IsEncrypted": false,
  "Values": {
    "AzureWebJobsStorage": "UseDevelopmentStorage=true",
    "FUNCTIONS_WORKER_RUNTIME": "dotnet-isolated",
    "AZURE_FUNCTIONS_ENVIRONMENT": "Development",
    "SqlConnectionString": "Server=localhost;Database=SFA.DAS.EmploymentVerification.Database;Integrated Security=True;TrustServerCertificate=True;",
    "DasSharedServiceBusConnection": "<DEVELOPMENT-SERVICE-BUS-CONNECTION>",
    "DasSharedServiceBusTopicName": "bundle-1",
    "VerifyNotEmployedCompletedTopicName": "bundle-1",
    "EvsQueueName": "sfa-das-evs-verify-not-employed",
    "EvsSubscriptionName": "sfa-das-evs-verify-not-employed",
    "ServiceBusSetupEnabled": "false",
    "EmploymentCheckRetrySchedule": "0 */5 * * * *",
    "AzureWebJobs.RetryEmploymentChecksTimerTrigger.Disabled": "true",
    "EmploymentCheckApiUrl": "http://127.0.0.1:5221/api/EmploymentCheck/RegisterCheck"
  }
}
```

Use valid JSON (no `//` comments). Never commit credentials or local settings containing secrets. Start Azurite if using `UseDevelopmentStorage=true`.

**Service Bus setup:** When `ServiceBusSetupEnabled=true`, EVS can create its queue and subscription if missing, using the configured SQL filter and forwarding. The shared `bundle-1` **topic must already exist**. For existing subscriptions, startup validates the expected destination and rules; it does **not** silently overwrite mismatched rules or forwarding, and it may remove the `$Default` rule. Use `true` only when your identity has the required management permissions and you are allowed to manage these resources. Otherwise, use `false` and have the resources provisioned beforehand. This setting does not create the separate Specs completion subscription.

With the example schedule, the timer checks for due work every five minutes. `EmploymentCheckRetryBatchSize` defaults to 50. `EmploymentCheckRetry__MaximumRetries` defaults to 2, and `EmploymentCheckRetry__DelayDays` defaults to 30. The delay starts when EVS processes the failure. Keep the timer disabled for Specs and when using shared services. To exercise the timer itself, enable it only against isolated resources.

**Employment Check API:** For the real API, follow its own local-running documentation and set `EmploymentCheckApiUrl` to its reachable endpoint (or use an approved development endpoint). If it cannot be run locally, use a mock that accepts `POST /api/EmploymentCheck/RegisterCheck`, records the request and returns a successful HTTP status. The Specs project starts its own WireMock automatically; do not start another mock on the same port when running Specs.

### 3. Run the Function

In Visual Studio, set `SFA.DAS.EmploymentVerificationService.Functions` as the startup project and run with **Ctrl+F5** (or **F5** for debugging). Confirm the Service Bus trigger starts. Avoid two EVS Function instances consuming from the same development queue, as they compete for messages.

## Run Reqnroll acceptance tests

PV2-4341 has three Reqnroll scenarios covering initial VerifyNotEmployed registration, a successful NotEmployed result, and a successful Employed result.

PV2-4413 retry-specific Reqnroll scenarios are not yet implemented. The retry test infrastructure is available, and the scenarios will use the dedicated SQL and Service Bus resources described below. The retry helpers make the scenario's retry due immediately, so the tests require no 30-day wait.

The `SFA.DAS.EmploymentVerificationService.Specs` project uses a separately started local EVS Functions host, SQL Server, Service Bus, and WireMock. Run these scenarios only after confirming that Service Bus routing and SQL are dedicated to the test run. If isolation is unavailable, use the local checks below.

1. Deploy the current EVS DACPAC, including post-deployment lookup data, to a dedicated test database. Set `SqlConnectionString` in the Functions host and `ConnectionStrings:EmploymentVerificationConnectionString` in Specs to point to that same database. The Specs identity needs permission to read and update scenario rows and clean them up.
2. Configure `DasSharedServiceBusConnection`, `DasSharedServiceBusTopicName`, `EvsSubscriptionName`, and `EvsQueueName` in both processes for the isolated, pre-provisioned resources. The input subscription must forward `VerifyNotEmployed` and `EmploymentCheckCompletedEvent` to the isolated queue consumed by the local Function. Give each process the Send or Listen permissions it needs. Keep `ServiceBusSetupEnabled=false` for the acceptance test host. Do not create, change, delete, or purge shared Service Bus resources for a test run.
3. In the local Functions host, use the Development environment, set `EmploymentCheckApiUrl` to `http://127.0.0.1:5221/api/EmploymentCheck/RegisterCheck`, and keep `AzureWebJobs.RetryEmploymentChecksTimerTrigger.Disabled=true`. Leave port 5221 free for Specs. Run one scenario at a time and keep other workers off the test database and queue.
4. Set `EvsSpecsUseIsolatedInfrastructure=true` in Specs after verifying the routing and database. Without this opt-in, the Reqnroll setup skips the scenarios. Start the Functions host and run the scenarios from Visual Studio Test Explorer. Starting the Function with **Ctrl+F5** keeps the host running without attaching the debugger.

Specs reads `appSettings.json`, optional `appSettings.Development.json`, and environment variables in that order. Use `__` for nested environment settings, such as `ConnectionStrings__EmploymentVerificationConnectionString`. Keep credentials out of source control. Use the same retry settings in Specs and the Functions host.

### EVS input subscription

On the isolated input topic configured by `DasSharedServiceBusTopicName`, configure `EvsSubscriptionName` to forward to `EvsQueueName`. Add a SQL filter rule named `EvsMessages` with this expression. Remove the catch-all `$Default` rule so only matching input messages are forwarded.

```sql
[NServiceBus.EnclosedMessageTypes] LIKE '%SFA.DAS.EmploymentVerificationService.Messages.Learner.Commands.VerifyNotEmployed%'
OR [NServiceBus.EnclosedMessageTypes] LIKE '%SFA.DAS.EmploymentCheck.Types.EmploymentCheckCompletedEvent%'
```

### Specs outcome subscription

The output topic defaults to the isolated input topic. If using a separate isolated output topic, set `VerifyNotEmployedCompletedTopicName` in both processes. Pre-provision a non-forwarding subscription on that topic. Specs uses `sfa-das-evs-verify-not-employed-completed` by default, or the name in `EvsSpecsOutcomeSubscription`.

Use an isolated subscription with a rule that includes both outcome events and excludes catch-all traffic:

```sql
[NServiceBus.EnclosedMessageTypes] LIKE
'SFA.DAS.EmploymentVerificationService.Messages.Learner.Events.VerifyNotEmployedCompleted%'
OR [NServiceBus.EnclosedMessageTypes] LIKE
'SFA.DAS.EmploymentVerificationService.Messages.Learner.Events.VerifyNotEmployedFailed%'
```

Specs peeks at outcome messages and matches the original request correlation ID. It leaves the messages on the subscription.

### Retry test helpers

Assert the stored retry schedule before calling `MakeRetryDueAsync`. This helper changes the due time only for the current scenario's `AwaitingRetry` verification and commits only when one row matches. `RunRetryAsync` requires that the scenario owns the sole due verification and invokes the retry service directly for one item. WireMock can return different registration statuses across attempts and expose their request bodies and correlation IDs for assertions.

### Local checks without Service Bus

Run the application and EVS unit tests from the repository root:

```powershell
dotnet test src/SFA.DAS.EmploymentVerificationService.Application.UnitTests -c Release
dotnet test src/SFA.DAS.EmploymentVerificationService.UnitTests -c Release
```

The `SpecsInfrastructure` NUnit category uses local WireMock. Before running the `SqlRepository` category, set the `EvsRepositoryTestSqlConnection` environment variable in the test shell to point to an isolated local SQL Server that lets the fixture create and remove its temporary database. Keep this connection separate from the acceptance test database configuration. Run these commands from the repository root:

```powershell
dotnet test src/SFA.DAS.EmploymentVerificationService.Specs -c Release --filter 'TestCategory=SpecsInfrastructure'
dotnet test src/SFA.DAS.EmploymentVerificationService.Specs -c Release --filter 'TestCategory=SqlRepository'
```
