@VerifyEmployed
Feature: Verify that a learner is employed

    Scenario: Receive employment check request - new request
        Given a VerifyEmployed check has been published by a consuming service
        When EVS receives the request
        And the same request has not been received previously
        Then the request details are stored in EVS with Request Status ‘In Progress’ and NumberOfAttempts '1'
        And EVS constructs the outgoing RegisterEmploymentCheck request to the Employment Check service
        And the request is submitted

    Scenario: Process response - Employed = true
        Given the employment check result has been received from the Employment Check service
        And the employment check request has completed successfully (no errors or exceptions)
        And the result returns an employed = ‘true’ result (success response)
        When the result is processed
        And the result is matched to the verify request
        Then the status value stored in EVS for the employment verification request is updated to ‘Completed’
        And the result is stored in EVS for the employment verification response with Employed=True
        And EVS publishes the VerifyEmploymentCompleted message with Employed=True

    Scenario: Process response - Employed = false
        Given the employment check result has been received from the Employment Check service
        And the employment check request has completed successfully (no errors or exceptions)
        And the result returns an employed = ‘false’ result (failure response)
        When the result is processed
        And the result is matched to the verify request
        Then the result is stored in EVS for the employment check response with Employed=False
        And an Employed status is stored in EVS for the employment check request
        And EVS publishes the VerifyEmploymentCompleted message with Employed=False
