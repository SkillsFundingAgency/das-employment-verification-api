@PV2-4413
Feature: Retry failed employment checks
    An employment verification can be retried twice after a failed attempt.

    Scenario: First and second failed attempts
        Given an employment check has been registered for the verification
        When the Employment Check service reports a failed first attempt
        Then attempt 1 is marked Failed and the failure is recorded
        And the verification is AwaitingRetry with a retry scheduled after 30 days
        And no terminal failure event is published while retries remain
        When the scheduled retry becomes due and EVS processes it
        Then attempt 2 is registered
        When the Employment Check service reports a failed second attempt
        Then attempt 2 is marked Failed and the failure is recorded
        And the verification is AwaitingRetry with a retry scheduled after 30 days
        And no terminal failure event is published while retries remain
        When the scheduled retry becomes due and EVS processes it
        Then attempt 3 is registered

    Scenario: Retry after 30 days
        Given an employment check has been registered for the verification
        When the Employment Check service reports a failed first attempt
        Then the verification is AwaitingRetry with a retry scheduled after 30 days
        When EVS processes retries again
        Then no additional check or registration is created
        When the scheduled retry becomes due and EVS processes it
        Then attempt 2 is registered
        And the retry keeps the original verification and business request details
        And the new check records when the retry was initiated
        When EVS processes retries again
        Then no additional check or registration is created

    Scenario: Third failed attempt
        Given an employment check has been registered for the verification
        When the Employment Check service reports a failed first attempt
        And the scheduled retry becomes due and EVS processes it
        And the Employment Check service reports a failed second attempt
        And the scheduled retry becomes due and EVS processes it
        And the Employment Check service reports a failed third attempt
        Then the verification is Failed with three failed checks and no further retry
        And a VerifyNotEmployedFailed event contains the original correlation ID and persisted failure reason
        When EVS processes retries again
        Then no additional check or registration is created
        And no VerifyNotEmployedCompleted event is published

    Scenario: Registration fails on the final retry
        Given the Employment Check API rejects the third registration with HTTP 503
        And an employment check has been registered for the verification
        When the Employment Check service reports a failed first attempt
        And the scheduled retry becomes due and EVS processes it
        And the Employment Check service reports a failed second attempt
        And the scheduled retry becomes due and EVS processes it
        Then the verification is Failed with three failed checks and no further retry
        And the third check records the HTTP 503 registration failure
        And a VerifyNotEmployedFailed event contains the original correlation ID and persisted failure reason
