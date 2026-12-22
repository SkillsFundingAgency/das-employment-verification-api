# DAS Employment Verification Service (EVS)

<img src="https://avatars.githubusercontent.com/u/9841374?s=200&v=4" align="right" alt="UK Government logo">

<!-- Build status badge placeholder: add the EVS Azure Pipelines build URL when available. -->
[![Jira Project](https://img.shields.io/badge/Jira-Project-blue)](https://skillsfundingagency.atlassian.net/secure/RapidBoard.jspa?rapidView=782&projectKey=PV2)
[![Confluence Project](https://img.shields.io/badge/Confluence-Project-blue)](https://skillsfundingagency.atlassian.net/wiki/spaces/NDL/pages/5300453570/Employment+Verification+Service+V2)
[![License](https://img.shields.io/badge/license-MIT-lightgrey.svg?longCache=true&style=flat-square)](https://opensource.org/licenses/MIT)

EVS processes employment verification requests for Payments v2. It receives `VerifyNotEmployed` and `VerifyEmployed` commands through Azure Service Bus, registers employment checks with the Employment Check API, stores verification outcomes in SQL Server and publishes completion events.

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
    "ServiceBusSetupEnabled": "true",
    "EmploymentCheckApiUrl": "http://127.0.0.1:5221/api/EmploymentCheck/RegisterCheck"
  }
}
```

Use valid JSON (no `//` comments). Never commit credentials or local settings containing secrets. Start Azurite if using `UseDevelopmentStorage=true`.

**Service Bus setup:** When `ServiceBusSetupEnabled=true`, EVS can create its queue and subscription if missing, forwarding both commands and `EmploymentCheckCompletedEvent` to the EVS queue. The shared `bundle-1` **topic must already exist**. Only when `ServiceBusSetupEnabled=true`, startup updates the existing `EvsMessages` SQL expression in place if it differs from the configured filter. It first validates forwarding and rejects missing or unexpected rules, unsupported filters, SQL parameters and rule actions. It may remove `$Default` after successful validation and any required update. Use `true` only when your identity has the required management permissions and you are allowed to manage these resources. Otherwise, use `false` and have the resources provisioned beforehand. Both completion events use `VerifyNotEmployedCompletedTopicName`. EVS does not create the separate Specs completion subscription.

**Employment Check API:** For the real API, follow its own local-running documentation and set `EmploymentCheckApiUrl` to its reachable endpoint (or use an approved development endpoint). If it cannot be run locally, use a mock that accepts `POST /api/EmploymentCheck/RegisterCheck`, records the request and returns a successful HTTP status. The Specs project starts its own WireMock automatically; do not start another mock on the same port when running Specs.

### 3. Run the Function

In Visual Studio, set `SFA.DAS.EmploymentVerificationService.Functions` as the startup project and run with **Ctrl+F5** (or **F5** for debugging). Confirm the Service Bus trigger starts. Avoid two EVS Function instances consuming from the same development queue, as they compete for messages.

## Run unit tests

In Visual Studio, open **Test > Test Explorer** and run the two projects ending in `.UnitTests`. The Functions host is only needed for acceptance tests.

## Run Reqnroll acceptance tests

The **`SFA.DAS.EmploymentVerificationService.Specs`** project contains the Reqnroll acceptance tests. They publish messages to real development Service Bus and verify the actual Function processing, SQL changes, EC registration through WireMock and outgoing events. The EVS Function must be started separately before running them.

1. Start the local Function with the same Service Bus namespace and SQL database used by Specs; point `EmploymentCheckApiUrl` to `http://127.0.0.1:5221/api/EmploymentCheck/RegisterCheck`.
2. In the Specs project, use a local `appSettings.Development.json` to override `appSettings.json`. Set `EmploymentVerificationConnectionString` under `ConnectionStrings` and set `DasSharedServiceBusConnection` at the top level or as an environment variable. Keep the local file out of Git. The Specs connection needs Send access to `bundle-1` and Listen access to the completion subscription.
3. Leave port **5221** free: Specs starts its own WireMock server there. Run only one Specs process at a time.
4. In Visual Studio, open **Test > Test Explorer**, select all six scenarios in the Specs project and click **Run**. Starting the Function with Ctrl+F5 can avoid disabled Test Explorer actions during debugging.

### Specs completion subscription

The development `bundle-1` topic must have this **non-forwarding** subscription for Specs to inspect outbound events:

- **Subscription:** `sfa-das-evs-verify-not-employed-completed`
- **Rule filter:**

```sql
[NServiceBus.EnclosedMessageTypes] LIKE
'SFA.DAS.EmploymentVerificationService.Messages.Learner.Events.VerifyNotEmployedCompleted%'
OR [NServiceBus.EnclosedMessageTypes] LIKE
'SFA.DAS.EmploymentVerificationService.Messages.Learner.Events.VerifyEmploymentCompleted%'
```

Remove the `$Default` catch-all rule. Specs peek at matching completion events and correlate them by the original request correlation ID; they do not remove these messages. Do not purge shared Service Bus entities or run overlapping Specs processes against the same subscription.
