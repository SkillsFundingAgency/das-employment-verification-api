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

- .NET 10 SDK and Azure Functions Core Tools v4 with .NET 10 isolated worker support.
- Azurite for local Functions storage. Use the CLI or your Visual Studio installation.
- A local SQL Server instance or SQL Server LocalDB. Install SQL Server Data Tools (SSDT) to build the SQL project with Visual Studio MSBuild. Publish the DACPAC using SSDT or SqlPackage.
- Access to the approved Azure Service Bus route. Functions needs **Listen** on the EVS queue and **Send** on the output topic. Specs needs **Send** on the input and output topics and **Listen** on its outcome subscription for peeking. Use namespace-scoped connection settings that cover the required entities. Acceptance tests use pre-provisioned resources and do not require Manage permissions.
- Visual Studio with Azure development tools for F5 or Test Explorer. The Functions host and tests can also run from PowerShell.

## Local setup

### 1. Build and publish the database

From the repository root in a Visual Studio Developer PowerShell with SSDT installed, build the full solution:

```powershell
msbuild src/SFA.DAS.EmploymentVerificationService.sln /restore /p:Configuration=Release
```

With a database already deployed, the .NET SDK can build the Functions and Specs projects directly:

```powershell
dotnet build src/SFA.DAS.EmploymentVerificationService.Functions -c Release
dotnet build src/SFA.DAS.EmploymentVerificationService.Specs -c Release
```

In Visual Studio, right-click `SFA.DAS.EmploymentVerification.Database` and select **Publish**, or publish its Release DACPAC with SqlPackage. Target a dedicated local acceptance database. Include the project's post-deployment script, which seeds the EVS lookup data. Confirm the verification status lookup contains `AwaitingRetry` (5), `RetryInProgress` (6), and `Failed` (9), and that the check status lookup contains `Failed` (4). Both processes must use this same database. The Functions identity needs read/write access, and Specs needs read, update, and delete access for scenario assertions, due-time changes, and cleanup.

### 2. Configure Functions and start Azurite

Create `src/SFA.DAS.EmploymentVerificationService.Functions/local.settings.json` from this example. Replace the placeholders using your approved local settings. Keep credentials and local settings out of source control.

```json
{
  "IsEncrypted": false,
  "Values": {
    "AzureWebJobsStorage": "UseDevelopmentStorage=true",
    "FUNCTIONS_WORKER_RUNTIME": "dotnet-isolated",
    "AZURE_FUNCTIONS_ENVIRONMENT": "Development",
    "SqlConnectionString": "<ACCEPTANCE-SQL-CONNECTION>",
    "DasSharedServiceBusConnection": "<SERVICE-BUS-CONNECTION>",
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

Use valid JSON without comments. Start `azurite` in a separate terminal and leave it running. With `UseDevelopmentStorage=true`, use the default local ports 10000–10002. If your Azurite instance uses custom ports, configure matching endpoints in `AzureWebJobsStorage`.

Reqnroll starts and stops WireMock on port 5221 for each scenario. Leave that port free and run the Functions host in Development so the client sends the registration without acquiring a bearer token. The real Employment Check API is unnecessary. Keep the retry timer disabled throughout the acceptance run.

### 3. Verify the Service Bus route before starting Functions

The established route uses `bundle-1` for input and output. The input subscription `sfa-das-evs-verify-not-employed` forwards to the queue with the same name. The Functions Service Bus trigger listens to `EvsQueueName`. The subscription's `EvsMessages` SQL rule matches the publisher's `NServiceBus.EnclosedMessageTypes` application property, which contains the assembly-qualified message type:

```sql
[NServiceBus.EnclosedMessageTypes] LIKE '%SFA.DAS.EmploymentVerificationService.Messages.Learner.Commands.VerifyNotEmployed%'
OR [NServiceBus.EnclosedMessageTypes] LIKE '%SFA.DAS.EmploymentCheck.Types.EmploymentCheckCompletedEvent%'
```

Specs peeks at a non-forwarding subscription on the output topic and finds events by type and original request correlation ID. It defaults to `sfa-das-evs-verify-not-employed-completed`. Set `EvsSpecsOutcomeSubscription` to use a separate pre-provisioned observer on the same topic. The observer for all seven tests needs both rules:

| SQL rule | SQL filter |
|---|---|
| `EvsCompleted` | `[NServiceBus.EnclosedMessageTypes] LIKE 'SFA.DAS.EmploymentVerificationService.Messages.Learner.Events.VerifyNotEmployedCompleted%'` |
| `EvsFailed` | `[NServiceBus.EnclosedMessageTypes] LIKE 'SFA.DAS.EmploymentVerificationService.Messages.Learner.Events.VerifyNotEmployedFailed%'` |

A completion-only observer covers PV2-4341. Arrange for the route owner to supply an observer with both filters for PV2-4413. EVS publishes to the topic. The subscription rules let Specs observe broker acceptance, and the scenarios require no downstream application to process either event.

Use `bundle-1` only when the route owner confirms that no other subscription will route test events into shared workflows, there are no catch-all rules on the test routes, and the EVS queue has no unrelated active backlog or competing consumers. Keep `ServiceBusSetupEnabled=false` in the acceptance host. The setup service can manage the input queue and subscription when enabled. The outcome subscription is managed separately.

### 4. Start the Functions host

Start one host after the SQL and Service Bus checks pass. From the repository root, run:

```powershell
Push-Location src/SFA.DAS.EmploymentVerificationService.Functions
func start
Pop-Location
```

Or set `SFA.DAS.EmploymentVerificationService.Functions` as the Visual Studio startup project and press **Ctrl+F5** or **F5**. Confirm that `EmploymentVerificationServiceBusTrigger` starts and that the retry timer is disabled.

## Run Reqnroll acceptance tests

There are seven scenarios:

| Feature | Scenarios |
|---|---|
| PV2-4341 | Initial `VerifyNotEmployed` registration, successful `NotEmployed` result, and successful `Employed` result |
| PV2-4413 Jira criteria | First and second failed attempts, retry after 30 days, and third failed attempt |
| PV2-4413 regression | Registration fails on the final retry with HTTP 503 |

Specs reads `appSettings.json` and the optional `appSettings.Development.json` from the test output directory, then applies environment variables as overrides. The Specs project copies the JSON files to the output when present. Configure Specs separately from Functions `local.settings.json`. Set the following in the test shell or use the corresponding JSON keys in the optional local file. Keep credentials out of source control.

| Environment variable | Value |
|---|---|
| `ConnectionStrings__EmploymentVerificationConnectionString` | The same acceptance database as Functions `SqlConnectionString` |
| `DasSharedServiceBusConnection` | Connection for the same Service Bus namespace with the Specs permissions above |
| `DasSharedServiceBusTopicName` | Optional. Defaults to `bundle-1` when absent. An empty or whitespace-only value is invalid. If overridden, use the topic that forwards EVS input messages to the Functions queue. |
| `VerifyNotEmployedCompletedTopicName` | The same output topic as the host. Specs falls back to the input topic when unset |
| `EvsSpecsOutcomeSubscription` | The approved observer capturing both outcomes. Set this when using a subscription other than the default |

Run from the repository root in the test shell. Use one runner process because the scenarios all bind port 5221. The filter selects the two acceptance feature classes, and the run settings disable NUnit workers.

```powershell
dotnet test src/SFA.DAS.EmploymentVerificationService.Specs -c Release --filter 'FullyQualifiedName~VerifyThatALearnerIsNotEmployedFeature|FullyQualifiedName~RetryFailedEmploymentChecksFeature' -- RunConfiguration.MaxCpuCount=1 NUnit.NumberOfTestWorkers=0
```

In Visual Studio Test Explorer, run the seven scenarios individually with the same environment and the local host running.

Each scenario uses a fresh correlation ID. On teardown, Specs deletes the matching verification and its linked checks in a transaction, including after a failed step. If the test process is forcibly terminated, teardown may not run. Use the scenario correlation ID to identify leftover rows in the local database. The acceptance scenarios use the database deployed during local setup.

### Retry scenarios

The retry policy defaults to **2 retries** and **30 days**. Both settings are configurable via `EmploymentCheckRetry__MaximumRetries` and `EmploymentCheckRetry__DelayDays`. Keep both processes on the defaults for this suite, which asserts the two-retry, 30-day policy. The timer schedule and batch size are configured separately through `EmploymentCheckRetrySchedule` and `EmploymentCheckRetryBatchSize` (default 50).

On a failed attempt with retries remaining, the verification becomes `AwaitingRetry`. A successful claim sets it to `RetryInProgress` while the new registration is attempted. Specs asserts the stored 30-day schedule first. `MakeRetryDueAsync` changes the due time only for the current scenario's `AwaitingRetry` verification and commits only when one row matches. `RunRetryAsync` checks the expected eligible candidates and directly invokes the retry service for one item. **No 30-day wait or running timer is required.**

### Timer configuration and testing

The Functions timer uses the six-field NCRONTAB setting `EmploymentCheckRetrySchedule`. The example `0 */5 * * * *` runs every five minutes. `EmploymentCheckRetryBatchSize` defaults to 50 and must be positive. Keep `AzureWebJobs.RetryEmploymentChecksTimerTrigger.Disabled=true` throughout the acceptance suite so the timer cannot claim work intended for a scenario.

Run the existing timer unit tests without a Functions host or Service Bus connection.

```powershell
dotnet test src/SFA.DAS.EmploymentVerificationService.UnitTests -c Release --filter 'FullyQualifiedName~RetryEmploymentChecksTimerTriggerTests'
```

For a separate timer smoke test, use an isolated database, an approved test route and an Employment Check API test endpoint. Enable the timer in that host, use a short test schedule and seed one eligible `AwaitingRetry` verification. Verify from the host logs and SQL that the timer picks up the due row and the retry registers a new check. Restore the normal schedule and disable the timer before returning to the acceptance setup.

### Local tests without Service Bus

Run these separately from the acceptance suite:

```powershell
dotnet test src/SFA.DAS.EmploymentVerificationService.Application.UnitTests -c Release
dotnet test src/SFA.DAS.EmploymentVerificationService.UnitTests -c Release
```

## Deployment and handover

The [Azure Pipelines definition](azure-pipelines.yml) builds the Functions package and SQL DACPAC. The [deployment job](pipeline-templates/job/deploy.yml) deploys the DACPAC before the Functions package. Confirm that the release applies the lookup seeds before enabling retry processing. Review any possible data loss flagged by the DACPAC before using the pipeline override.

For each environment, record the SQL target, Functions storage, Service Bus topic and queue route, and the outcome subscription rules if acceptance testing will be run there. Verify the Functions identity has the required access. Configure the environment's `EmploymentCheckApiUrl` and `EmploymentCheckApiScope` for authenticated API calls outside Development. Record the timer enablement, schedule, batch size and retry policy, and check startup logs for trigger binding errors. Share setting names and ownership with the team and keep credentials in the environment's secret store.

## Troubleshooting

| Symptom | Check |
|---|---|
| Missing retry status or SQL foreign-key error | Publish the current DACPAC with its post-deployment script and verify the lookup IDs in the catalog both processes use. |
| Registration goes to port 5001 or returns connection refused | Set `EmploymentCheckApiUrl` to the HTTP WireMock URL on port 5221. Leave the port free until the scenario starts its mock. |
| Storage connection fails | Start Azurite and match its ports to `AzureWebJobsStorage`. |
| Functions host starts but commands are not processed | Check trigger startup, queue name, Listen permissions, competing consumers, subscription forwarding, and the two `EvsMessages` type matches. |
| Specs times out waiting for `VerifyNotEmployedFailed` | Verify `EvsFailed` on the selected observer, its output topic, and the Specs Listen permission. A completion-only observer cannot see failed events. |
