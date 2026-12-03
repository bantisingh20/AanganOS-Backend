-- Migration 00000011: society-level (common) maintenance expenses.
-- A ledger entry is either wing-level (CommunityId = the wing) or society-level
-- (CommunityId = all-zero GUID, OrganizationId = the society, Scope = 'Society').
-- Safe to run more than once.

PRINT 'Executing 00000011_maintenance_expense_scope.sql...';
GO

IF OBJECT_ID('dbo.MaintenanceExpenses') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.MaintenanceExpenses') AND name = 'OrganizationId')
BEGIN
    ALTER TABLE dbo.MaintenanceExpenses ADD OrganizationId UNIQUEIDENTIFIER NULL;
    PRINT 'Added OrganizationId column to dbo.MaintenanceExpenses.';
END
GO

IF OBJECT_ID('dbo.MaintenanceExpenses') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.MaintenanceExpenses') AND name = 'Scope')
BEGIN
    ALTER TABLE dbo.MaintenanceExpenses ADD Scope NVARCHAR(20) NULL;
    PRINT 'Added Scope column to dbo.MaintenanceExpenses.';
END
GO

-- Back-fill: older wing-level rows get their wing's organization and the 'Wing' scope.
IF OBJECT_ID('dbo.MaintenanceExpenses') IS NOT NULL
BEGIN
    UPDATE e
    SET e.OrganizationId = c.OrganizationId
    FROM dbo.MaintenanceExpenses e
    JOIN dbo.Communities c ON c.Id = e.CommunityId
    WHERE e.OrganizationId IS NULL
      AND e.CommunityId <> '00000000-0000-0000-0000-000000000000';

    UPDATE dbo.MaintenanceExpenses
    SET Scope = CASE WHEN CommunityId = '00000000-0000-0000-0000-000000000000' THEN 'Society' ELSE 'Wing' END
    WHERE Scope IS NULL;
END
GO

IF OBJECT_ID('dbo.MaintenanceExpenses') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_MaintenanceExpense_OrganizationId_SpentOnUtc' AND object_id = OBJECT_ID('dbo.MaintenanceExpenses'))
BEGIN
    CREATE INDEX IX_MaintenanceExpense_OrganizationId_SpentOnUtc ON dbo.MaintenanceExpenses (OrganizationId, SpentOnUtc);
    PRINT 'Created index IX_MaintenanceExpense_OrganizationId_SpentOnUtc.';
END
GO

PRINT '00000011_maintenance_expense_scope.sql executed successfully.';
GO
