/*
Post-Deployment Script Template							
--------------------------------------------------------------------------------------
 This file contains SQL statements that will be appended to the build script.		
 Use SQLCMD syntax to include a file in the post-deployment script.			
 Example:      :r .\myfile.sql								
 Use SQLCMD syntax to reference a variable in the post-deployment script.		
 Example:      :setvar TableName MyTable							
               SELECT * FROM [$(TableName)]					
--------------------------------------------------------------------------------------
*/
SET NOCOUNT ON;
GO

-- Lookup rows required by initial employment checks
IF NOT EXISTS (SELECT 1 FROM [EVS].[VerificationType] WHERE [Id] = 1)
    INSERT INTO [EVS].[VerificationType] ([Id], [Description]) VALUES (1, 'NonEmployment');

IF NOT EXISTS (SELECT 1 FROM [EVS].[VerificationType] WHERE [Id] = 2)
    INSERT INTO [EVS].[VerificationType] ([Id], [Description]) VALUES (2, 'Employment');

IF NOT EXISTS (SELECT 1 FROM [EVS].[VerificationStatus] WHERE [Id] = 2)
    INSERT INTO [EVS].[VerificationStatus] ([Id], [Description]) VALUES (2, 'InProgress');

IF NOT EXISTS (SELECT 1 FROM [EVS].[EmploymentCheckStatus] WHERE [Id] = 1)
    INSERT INTO [EVS].[EmploymentCheckStatus] ([Id], [Description]) VALUES (1, 'InProgress');

IF NOT EXISTS (SELECT 1 FROM [EVS].[EmploymentCheckStatus] WHERE [Id] = 2)
    INSERT INTO [EVS].[EmploymentCheckStatus] ([Id], [Description]) VALUES (2, 'Employed');
ELSE
    UPDATE [EVS].[EmploymentCheckStatus] SET [Description] = 'Employed'
    WHERE [Id] = 2 AND [Description] <> 'Employed';

IF NOT EXISTS (SELECT 1 FROM [EVS].[EmploymentCheckStatus] WHERE [Id] = 3)
    INSERT INTO [EVS].[EmploymentCheckStatus] ([Id], [Description]) VALUES (3, 'NotEmployed');

IF NOT EXISTS (SELECT 1 FROM [EVS].[EmploymentCheckStatus] WHERE [Id] = 4)
    INSERT INTO [EVS].[EmploymentCheckStatus] ([Id], [Description]) VALUES (4, 'Failed');

IF NOT EXISTS (SELECT 1 FROM [EVS].[VerificationStatus] WHERE [Id] = 7)
    INSERT INTO [EVS].[VerificationStatus] ([Id], [Description]) VALUES (7, 'Employed');

IF NOT EXISTS (SELECT 1 FROM [EVS].[VerificationStatus] WHERE [Id] = 8)
    INSERT INTO [EVS].[VerificationStatus] ([Id], [Description]) VALUES (8, 'NotEmployed');
GO
--Insert data into CheckType table
IF NOT EXISTS (SELECT 1 FROM [dbo].[CheckType])
INSERT INTO [dbo].[CheckType] (CheckTypeId, CheckType)
VALUES 
    ('1', 'Scheduled'),
    ('2', 'AdHoc')
GO

--Insert data into CommitmentStatus table
IF NOT EXISTS (SELECT 1 FROM [dbo].[CommitmentStatus])
INSERT INTO [dbo].[CommitmentStatus] (CommitmentStatusId, CommitmentStatus)
VALUES 
    ('1', 'Active'),
    ('2', 'Paused'),
    ('3', 'Stopped'),
    ('4', 'Inactive')
GO

--Insert data into PaymentStatus table
IF NOT EXISTS (SELECT 1 FROM [dbo].[PaymentStatus])
INSERT INTO [dbo].[PaymentStatus] (PaymentStatusId, PaymentStatus)
VALUES 
    ('0', 'Pending Approval'),
    ('1', 'Active'),
    ('2', 'Paused'),
    ('3', 'Cancelled'),
    ('4', 'Completed'),
    ('5', 'Deleted')
GO

--Insert data into PaymentStatus table
IF NOT EXISTS (SELECT 1 FROM [dbo].[ApprovalsStatus])
INSERT INTO [dbo].[ApprovalsStatus] (ApprovalsStatusId, Status)
VALUES 
    ('0', 'None'),
    ('1', 'Employer'),
    ('2', 'Provider'),
    ('3', 'Employer and Provider'),
    ('4', 'Transfer Sender'),
    ('5', 'All (Employer and Provider and TransferSender)')
GO

--Update ApprovalsStatusId = 7 where ApprovalsStatusId= 5
IF NOT EXISTS (SELECT 1 FROM [dbo].[ApprovalsStatus]  WHERE [ApprovalsStatusId] = 7)
	UPDATE [dbo].[ApprovalsStatus] 
    SET ApprovalsStatusId = 7
    WHERE ApprovalsStatusId = 5
GO


-- PV2-4341: The current verification and check model supersedes both generations of request and response tables.
IF OBJECT_ID(N'[EVS].[EmploymentCheckResponse]', N'U') IS NOT NULL
    DROP TABLE [EVS].[EmploymentCheckResponse];

IF OBJECT_ID(N'[EVS].[EmploymentVerificationResponse]', N'U') IS NOT NULL
    DROP TABLE [EVS].[EmploymentVerificationResponse];

IF OBJECT_ID(N'[EVS].[EmploymentCheckRequest]', N'U') IS NOT NULL
    DROP TABLE [EVS].[EmploymentCheckRequest];

IF OBJECT_ID(N'[EVS].[EmploymentVerificationRequest]', N'U') IS NOT NULL
    DROP TABLE [EVS].[EmploymentVerificationRequest];
GO
