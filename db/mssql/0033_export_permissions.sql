/*
    0033_export_permissions.sql
    Exporting a list to Excel becomes a permission of its own, so it can be granted or withdrawn
    per role (security requirement: data export restricted to authorised roles). Until now any
    user who could see a list could export it.

      * activation.export      Export activation requests (only those the user may see)
      * postactivation.export  Export post-activation requests (only those the user may see)
      * audit.export           Export the audit log

    Initial grants keep today's behaviour: activation.export and postactivation.export go to
    Administrator, ServiceDesk, Auditor and IspUser (an ISP user still exports only the own ISP's
    requests); audit.export goes to Administrator and Auditor, the roles that read the audit log.
    To withdraw export from a role, delete its row from sec.RolePermission; a re-run of this
    script does not put it back, because grants are only added when the permission is new.

    Permissions are read into the sign-in cookie on every request, so a change applies at once.
    Safe to re-run. Data only; the schema version is unchanged (23).
*/
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

DECLARE @New TABLE (Code nvarchar(100) PRIMARY KEY);

MERGE sec.Permission AS target
USING (VALUES
    (N'activation.export',     N'Export activation requests to Excel (only those the user may see)'),
    (N'postactivation.export', N'Export post-activation requests to Excel (only those the user may see)'),
    (N'audit.export',          N'Export the audit log to Excel')
) AS source (Code, Description)
    ON target.Code = source.Code
WHEN NOT MATCHED BY TARGET THEN
    INSERT (Code, Description) VALUES (source.Code, source.Description)
OUTPUT inserted.Code INTO @New (Code);

;WITH grants (RoleName, PermissionCode) AS
(
    SELECT r.Name, v.Code
    FROM dbo.Roles r
    CROSS JOIN (VALUES (N'activation.export'), (N'postactivation.export')) AS v (Code)
    WHERE r.Name IN (N'Administrator', N'ServiceDesk', N'Auditor', N'IspUser')

    UNION ALL
    SELECT r.Name, N'audit.export'
    FROM dbo.Roles r
    WHERE r.Name IN (N'Administrator', N'Auditor')
)
INSERT INTO sec.RolePermission (RoleId, PermissionId)
SELECT r.Id, p.PermissionId
FROM grants g
INNER JOIN @New n ON n.Code = g.PermissionCode
INNER JOIN dbo.Roles r ON r.Name = g.RoleName
INNER JOIN sec.Permission p ON p.Code = g.PermissionCode
WHERE NOT EXISTS
(
    SELECT 1 FROM sec.RolePermission rp
    WHERE rp.RoleId = r.Id AND rp.PermissionId = p.PermissionId
);
GO
