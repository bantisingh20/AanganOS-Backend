-- =====================================================================================================
-- Migration Script: 00000012_user_login_pin.sql
-- Purpose:
--   Optional login PIN (4-6 digits) as an alternative to the password.
--   1. Add dbo.Users.PinHash NVARCHAR(512) NULL (salted hash, like PasswordHash).
--   2. Users created from a resident join request signed up with a 4-digit PIN that was saved as
--      their password; copy it to PinHash so they get "Login with PIN" straight away.
-- Safe to run more than once.
-- =====================================================================================================

PRINT 'Executing 00000012_user_login_pin.sql...';
GO

IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Users') AND name = 'PinHash')
BEGIN
    ALTER TABLE dbo.Users ADD PinHash NVARCHAR(512) NULL;
    PRINT 'Added PinHash column to dbo.Users.';
END
GO

IF OBJECT_ID('dbo.ResidentJoinRequests') IS NOT NULL
BEGIN
    UPDATE u
    SET u.PinHash = u.PasswordHash
    FROM dbo.Users u
    WHERE u.PinHash IS NULL
      AND u.PasswordHash IS NOT NULL
      AND EXISTS (SELECT 1 FROM dbo.ResidentJoinRequests j WHERE j.PinHash = u.PasswordHash);
    PRINT 'Copied join-request PINs to dbo.Users.PinHash.';
END
GO
